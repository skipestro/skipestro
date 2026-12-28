using System.Net;
using System.Net.Http.Headers;

namespace Skipestro.Forges.Forgejo;

/// <summary>Issues and pull requests of one Forgejo instance, through its REST API.</summary>
public sealed class ForgejoAdapter : IIssueTracker, IForge, IDisposable
{
    private const int PageSize = 50;

    // About ten seconds: how long a merge waits for Forgejo to decide whether a fresh push can be merged.
    private const int MergeAttempts = 20;
    private static readonly TimeSpan MergeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly ForgeHttpClient _api;
    private readonly Uri _site;
    private readonly GitSignIn _signIn;

    public ForgejoAdapter(Uri baseUrl, string token, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        _site = baseUrl;

        // With a token for a password Forgejo does not look at the user name.
        _signIn = new GitSignIn(baseUrl.GetLeftPart(UriPartial.Authority), "skipestro", token);
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = new Uri(baseUrl, "api/v1/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _api = new ForgeHttpClient("Forgejo", http);
    }

    public IssueAddress? FindAddress(string url) => IssueUrl.Read(_site, url);

    public async Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken)
    {
        var issues = await _api.GetAllAsync<IssueDto>(page => $"repos/{project}/issues?state=open&type=issues&page={page}&limit={PageSize}", PageSize, cancellationToken);
        return issues.ConvertAll(Issue);
    }

    public async Task<SourceIssue?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken)
    {
        using var response = await _api.RequestAsync(HttpMethod.Get, $"repos/{project}/issues/{issue}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await _api.EnsureSuccessAsync(response, cancellationToken);
        var dto = await _api.ReadAsync<IssueDto>(response, cancellationToken);
        return dto.PullRequest is null ? Issue(dto) : null;
    }

    private static SourceIssue Issue(IssueDto issue) =>
        new(issue.Number, issue.Title, issue.Body ?? "", issue.HtmlUrl, (issue.Labels ?? []).Select(l => l.Name).ToList(), issue.State == "open");

    public Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Post, $"repos/{project}/issues/{issue}/comments", new { body }, cancellationToken);

    public Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { state = "closed" }, cancellationToken);

    public Task<GitRemote> GetGitRemoteAsync(string project, CancellationToken cancellationToken) =>
        Task.FromResult(new GitRemote(new Uri(_site, $"{project}.git").AbsoluteUri, _signIn));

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

    private sealed record RepositoryDto(string? DefaultMergeStyle, bool DefaultDeleteBranchAfterMerge);

    private sealed record ProjectDto(string FullName, string SshUrl, string? DefaultBranch, bool Archived, PermissionsDto? Permissions);

    private sealed record PermissionsDto(bool Push);

    private sealed record LabelDto(long Id, string Name);

    private sealed record IssueDto(long Number, string Title, string? Body, string HtmlUrl, string State, List<LabelDto>? Labels, PullLinkDto? PullRequest);

    private sealed record PullLinkDto(bool Merged);

    private sealed record BranchDto(string Ref);

    private sealed record PullDto(long Number, string HtmlUrl, string State, bool Merged, BranchDto Head);

    private sealed record ReviewDto(long Id, string State, string? Body, bool Dismissed, bool Official);

    private sealed record ReviewCommentDto(long Id, string? Path, long? Position, long? OriginalPosition, string? Body);
}
