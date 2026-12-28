using System.Net;
using System.Net.Http.Headers;

namespace AgentSwarm.Forges.Forgejo;

/// <summary>Issues and pull requests of one Forgejo instance, through its REST API.</summary>
public sealed class ForgejoAdapter : IIssueTracker, IForge, IDisposable
{
    private const int PageSize = 50;

    // About ten seconds: how long a merge waits for Forgejo to decide whether a fresh push can be merged.
    private const int MergeAttempts = 20;
    private static readonly TimeSpan MergeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly ForgeHttpClient _api;
    private UserDto? _user;

    public ForgejoAdapter(Uri baseUrl, string token, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = new Uri(baseUrl, "api/v1/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _api = new ForgeHttpClient("Forgejo", http);
    }

    public async Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken)
    {
        var login = await LoginAsync(cancellationToken);
        var issues = await _api.GetAllAsync<IssueDto>(page => $"repos/{project}/issues?state=open&type=issues&page={page}&limit={PageSize}", PageSize, cancellationToken);
        return issues.ConvertAll(i => new SourceIssue(i.Number, i.Title, i.Body ?? "", i.HtmlUrl, AssigneeOf(i.Assignees, login), (i.Labels ?? []).Select(l => l.Name).ToList()));
    }

    public async Task<IssueStatus?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken)
    {
        using var response = await _api.RequestAsync(HttpMethod.Get, $"repos/{project}/issues/{issue}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await _api.EnsureSuccessAsync(response, cancellationToken);
        var dto = await _api.ReadAsync<IssueStatusDto>(response, cancellationToken);
        var login = await LoginAsync(cancellationToken);
        return new IssueStatus(dto.State == "open", AssigneeOf(dto.Assignees, login));
    }

    private static IssueAssignee AssigneeOf(List<UserDto>? assignees, string login) => assignees switch
    {
        null or [] => IssueAssignee.Nobody,
        _ when assignees.Any(a => string.Equals(a.Login, login, StringComparison.OrdinalIgnoreCase)) => IssueAssignee.Master,
        _ => IssueAssignee.SomeoneElse,
    };

    public async Task AssignAsync(string project, long issue, CancellationToken cancellationToken) =>
        await _api.SendAsync(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { assignees = new[] { await LoginAsync(cancellationToken) } }, cancellationToken);

    public Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Post, $"repos/{project}/issues/{issue}/comments", new { body }, cancellationToken);

    public Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { state = "closed" }, cancellationToken);

    public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { body }, cancellationToken);

    public async Task<PullRequest> FindOrCreatePullRequestAsync(
        string project,
        string head,
        string baseBranch,
        string title,
        string body,
        CancellationToken cancellationToken)
    {
        var open = await _api.GetAllAsync<PullDto>(page => $"repos/{project}/pulls?state=open&page={page}&limit={PageSize}", PageSize, cancellationToken);
        if (open.Find(p => p.Head.Ref == head) is { } found)
        {
            return new PullRequest(found.Number, found.HtmlUrl);
        }

        var created = await _api.SendAsync<PullDto>(
            HttpMethod.Post,
            $"repos/{project}/pulls",
            new { head, @base = baseBranch, title, body },
            cancellationToken);
        return new PullRequest(created.Number, created.HtmlUrl);
    }

    public async Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken)
    {
        var pull = await _api.GetAsync<PullDto>($"repos/{project}/pulls/{number}", cancellationToken);
        var state = pull switch
        {
            { Merged: true } => PullRequestState.Merged,
            { State: "closed" } => PullRequestState.ClosedWithoutMerge,
            _ => PullRequestState.Open,
        };

        var reviews = await _api.GetAllAsync<ReviewDto>(page => $"repos/{project}/pulls/{number}/reviews?page={page}&limit={PageSize}", PageSize, cancellationToken);

        // Official is the decision of one whose word counts, which takes the right to write; the bot may not ask for the rights of
        // others. A reviewer's next decision, an approval too, has Forgejo dismiss the one before.
        var requests = new List<ChangesRequested>();
        foreach (var review in reviews.Where(r => r is { State: "REQUEST_CHANGES", Official: true, Dismissed: false }).OrderBy(r => r.Id))
        {
            var comments = await _api.GetAsync<List<ReviewCommentDto>>($"repos/{project}/pulls/{number}/reviews/{review.Id}/comments", cancellationToken);
            requests.Add(new ChangesRequested(
                review.Id,
                review.Body ?? "",
                comments.Select(c => new ReviewComment(c.Id, c.Path ?? "", c.Position is > 0 ? c.Position : c.OriginalPosition, c.Body ?? "")).ToList()));
        }

        return new PullRequestStatus(state, requests);
    }

    public async Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken)
    {
        var repository = await _api.GetAsync<RepositoryDto>($"repos/{project}", cancellationToken);
        var body = new Dictionary<string, object>
        {
            ["Do"] = repository.DefaultMergeStyle is { Length: > 0 } style ? style : "merge",
            ["head_commit_id"] = headCommit,
            ["delete_branch_after_merge"] = repository.DefaultDeleteBranchAfterMerge,
        };
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _api.RequestAsync(HttpMethod.Post, $"repos/{project}/pulls/{number}/merge", body, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict))
            {
                await _api.EnsureSuccessAsync(response, cancellationToken);
                return null;
            }

            // Forgejo answers the same while it still checks a fresh push and once it has found a conflict.
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var undecided = text.Contains("try again later", StringComparison.OrdinalIgnoreCase);
            if (undecided && attempt < MergeAttempts)
            {
                await Task.Delay(MergeRetryDelay, cancellationToken);
                continue;
            }

            return undecided ? "it conflicts with its base branch." : $"Forgejo refused: {text.Trim()}";
        }
    }

    public Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { state = "closed" }, cancellationToken);

    // Forgejo keeps the comments of a pull request with those of its issue, under one number.
    public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        CommentAsync(project, number, body, cancellationToken);

    public void Dispose() => _api.Dispose();

    public async Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken)
    {
        var projects = await _api.GetAllAsync<ProjectDto>(page => $"user/repos?page={page}&limit={PageSize}", PageSize, cancellationToken);
        return projects
            .Where(p => p is { Archived: false, Permissions.Push: true })
            .Select(p => new ForgeProject(p.FullName, p.SshUrl, string.IsNullOrEmpty(p.DefaultBranch) ? "main" : p.DefaultBranch))
            .ToList();
    }

    public async Task<ForgeUser> GetUserAsync(CancellationToken cancellationToken)
    {
        var user = await UserAsync(cancellationToken);
        return new ForgeUser(
            string.IsNullOrWhiteSpace(user.FullName) ? user.Login : user.FullName.Trim(),
            string.IsNullOrWhiteSpace(user.Email) ? null : user.Email);
    }

    /// <summary>The login of the user whose token the adapter holds.</summary>
    private async Task<string> LoginAsync(CancellationToken cancellationToken) => (await UserAsync(cancellationToken)).Login;

    /// <summary>The user whose token the adapter holds, asked once.</summary>
    private async Task<UserDto> UserAsync(CancellationToken cancellationToken) =>
        _user ??= await _api.GetAsync<UserDto>("user", cancellationToken);

    private sealed record RepositoryDto(string? DefaultMergeStyle, bool DefaultDeleteBranchAfterMerge);

    private sealed record ProjectDto(string FullName, string SshUrl, string? DefaultBranch, bool Archived, PermissionsDto? Permissions);

    private sealed record PermissionsDto(bool Push);

    private sealed record UserDto(string Login, string? FullName, string? Email);

    private sealed record LabelDto(long Id, string Name);

    private sealed record IssueDto(long Number, string Title, string? Body, string HtmlUrl, List<LabelDto>? Labels, List<UserDto>? Assignees);

    private sealed record IssueStatusDto(string State, List<UserDto>? Assignees);

    private sealed record BranchDto(string Ref);

    private sealed record PullDto(long Number, string HtmlUrl, string State, bool Merged, BranchDto Head);

    private sealed record ReviewDto(long Id, string State, string? Body, bool Dismissed, bool Official);

    private sealed record ReviewCommentDto(long Id, string? Path, long? Position, long? OriginalPosition, string? Body);
}
