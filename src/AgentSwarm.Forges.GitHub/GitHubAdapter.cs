using System.Net;
using System.Net.Http.Headers;

namespace AgentSwarm.Forges.GitHub;

/// <summary>Issues and pull requests on GitHub, or on a GitHub Enterprise Server, through its REST API.</summary>
public sealed class GitHubAdapter : IIssueTracker, IForge, IDisposable
{
    private const int PageSize = 100;
    private const int LongestTitle = 256;

    // About ten seconds: how long a merge waits for GitHub to decide whether a fresh push can be merged.
    private const int MergeAttempts = 20;
    private static readonly TimeSpan MergeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly ForgeHttpClient _api;
    private readonly string _graphQl;
    private readonly string _noReplyHost;
    private UserDto? _user;

    /// <param name="url">Where people open GitHub, e.g. <c>https://github.com</c>.</param>
    /// <param name="token">A personal access token of the user the master acts as.</param>
    /// <param name="timeProvider">Tells when a limit on requests is over.</param>
    /// <param name="handler">Answers in place of GitHub, for tests.</param>
    public GitHubAdapter(Uri url, string token, TimeProvider timeProvider, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        var root = new Uri(url.GetLeftPart(UriPartial.Authority) + "/");
        var isGitHubCom = root.Host is "github.com" or "www.github.com";
        _graphQl = isGitHubCom ? "https://api.github.com/graphql" : new Uri(root, "api/graphql").AbsoluteUri;
        _noReplyHost = isGitHubCom ? "users.noreply.github.com" : $"users.noreply.{root.Host}";

        // Followed, the redirect of an issue that was moved to another repository would pass it off as one of this.
        var http = new HttpClient(new RateLimitHandler(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, timeProvider))
        {
            BaseAddress = isGitHubCom ? new Uri("https://api.github.com/") : new Uri(root, "api/v3/"),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

        // GitHub refuses requests without one.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgentSwarm", null));
        _api = new ForgeHttpClient("GitHub", http);
    }

    public void Dispose() => _api.Dispose();

    public async Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken)
    {
        var login = await LoginAsync(cancellationToken);
        var issues = await _api.GetAllAsync<IssueDto>(page => $"repos/{project}/issues?state=open&per_page={PageSize}&page={page}", PageSize, cancellationToken);

        // To GitHub every pull request is an issue too.
        return issues
            .Where(i => i.PullRequest is null)
            .Select(i => new SourceIssue(i.Number, i.Title, i.Body ?? "", i.HtmlUrl, AssigneeOf(i.Assignees, login), (i.Labels ?? []).Select(l => l.Name).ToList()))
            .ToList();
    }

    public async Task<IssueStatus?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken)
    {
        using var response = await _api.RequestAsync(HttpMethod.Get, $"repos/{project}/issues/{issue}", null, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.MovedPermanently)
        {
            // The same is said of every issue of a repository that was renamed or is closed to the bot now, and those are not gone.
            await _api.GetAsync<ProjectDto>($"repos/{project}", cancellationToken);
            return null;
        }

        await _api.EnsureSuccessAsync(response, cancellationToken);
        var dto = await _api.ReadAsync<IssueDto>(response, cancellationToken);
        return new IssueStatus(dto.State == "open", AssigneeOf(dto.Assignees, await LoginAsync(cancellationToken)));
    }

    public async Task AssignAsync(string project, long issue, CancellationToken cancellationToken)
    {
        var login = await LoginAsync(cancellationToken);
        var assigned = await _api.SendAsync<IssueDto>(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { assignees = new[] { login } }, cancellationToken);
        if (AssigneeOf(assigned.Assignees, login) != IssueAssignee.Master)
        {
            // GitHub accepts such a request and drops the assignee.
            throw new ForgeException($"GitHub did not assign issue {issue} of {project} to {login}, who needs write access to the repository.");
        }
    }

    public Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Post, $"repos/{project}/issues/{issue}/comments", new { body }, cancellationToken);

    public Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { state = "closed" }, cancellationToken);

    public async Task<PullRequest> FindOrCreatePullRequestAsync(
        string project,
        string head,
        string baseBranch,
        string title,
        string body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(title);
        var owner = project.Split('/')[0];
        var open = await _api.GetAsync<List<PullDto>>($"repos/{project}/pulls?state=open&head={Uri.EscapeDataString($"{owner}:{head}")}", cancellationToken);
        var pull = open.Find(p => p.Head.Ref == head)
            ?? await _api.SendAsync<PullDto>(HttpMethod.Post, $"repos/{project}/pulls", new { head, @base = baseBranch, title = Shortened(title), body }, cancellationToken);
        return new PullRequest(pull.Number, pull.HtmlUrl);
    }

    /// <summary>GitHub refuses a longer title, while the task's comes from a person.</summary>
    private static string Shortened(string title)
    {
        if (title.Length <= LongestTitle)
        {
            return title;
        }

        var length = LongestTitle - 1;
        return string.Concat(title.AsSpan(0, char.IsHighSurrogate(title[length - 1]) ? length - 1 : length), "…");
    }

    public async Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken)
    {
        var pull = await _api.GetAsync<PullDto>($"repos/{project}/pulls/{number}", cancellationToken);
        return pull switch
        {
            { Merged: true } => new PullRequestStatus(PullRequestState.Merged, []),
            { State: "closed" } => new PullRequestStatus(PullRequestState.ClosedWithoutMerge, []),
            _ => new PullRequestStatus(PullRequestState.Open, await ChangeRequestsAsync(project, number, cancellationToken)),
        };
    }

    private async Task<IReadOnlyList<ChangesRequested>> ChangeRequestsAsync(string project, long number, CancellationToken cancellationToken)
    {
        var reviews = await _api.GetAllAsync<ReviewDto>(page => $"repos/{project}/pulls/{number}/reviews?per_page={PageSize}&page={page}", PageSize, cancellationToken);
        var standing = new List<ReviewDto>();
        foreach (var reviewer in reviews.Where(r => r is { User: not null, SubmittedAt: not null }).GroupBy(r => r.User!.Login))
        {
            // GitHub leaves a review as it was when its reviewer approves later.
            var approved = reviewer.Where(r => r.State == "APPROVED").Max(r => r.SubmittedAt);
            var asking = reviewer.Where(r => r.State == "CHANGES_REQUESTED" && (approved is null || r.SubmittedAt > approved)).ToList();
            if (asking.Count > 0 && await MayWriteAsync(project, reviewer.Key, cancellationToken))
            {
                standing.AddRange(asking);
            }
        }

        if (standing.Count == 0)
        {
            return [];
        }

        // Asked for by review, the comments would come without their lines.
        var comments = (await _api.GetAllAsync<ReviewCommentDto>(page => $"repos/{project}/pulls/{number}/comments?per_page={PageSize}&page={page}", PageSize, cancellationToken))
            .ToLookup(c => c.PullRequestReviewId);
        return standing
            .OrderBy(r => r.SubmittedAt)
            .Select(r => new ChangesRequested(
                r.Id,
                r.Body ?? "",
                comments[r.Id].Select(c => new ReviewComment(c.Id, c.Path ?? "", c.Line ?? c.OriginalLine, c.Body ?? "")).ToList()))
            .ToList();
    }

    private async Task<bool> MayWriteAsync(string project, string login, CancellationToken cancellationToken)
    {
        using var response = await _api.RequestAsync(HttpMethod.Get, $"repos/{project}/collaborators/{Uri.EscapeDataString(login)}/permission", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        // Custom roles and those between are told as one of the four old ones.
        await _api.EnsureSuccessAsync(response, cancellationToken);
        return (await _api.ReadAsync<PermissionDto>(response, cancellationToken)).Permission is "admin" or "write";
    }

    public async Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var pull = await _api.GetAsync<PullDto>($"repos/{project}/pulls/{number}", cancellationToken);
            if (pull.Merged)
            {
                return null;
            }

            if (pull.State == "closed")
            {
                return "it was closed.";
            }

            if (pull.Mergeable == false)
            {
                return "it conflicts with its base branch.";
            }

            if (pull.Mergeable == true)
            {
                break;
            }

            // Asking is what has GitHub find it out.
            if (attempt == MergeAttempts)
            {
                return "GitHub has yet to find out whether it can be merged; try again in a moment.";
            }

            await Task.Delay(MergeRetryDelay, cancellationToken);
        }

        var body = new { sha = headCommit, merge_method = await MergeMethodAsync(project, cancellationToken) };
        using var response = await _api.RequestAsync(HttpMethod.Put, $"repos/{project}/pulls/{number}/merge", body, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict))
        {
            await _api.EnsureSuccessAsync(response, cancellationToken);
            return null;
        }

        var refusal = (await _api.ReadAsync<RefusalDto>(response, cancellationToken)).Message ?? "it gave no reason.";
        return refusal.Contains("merge queue", StringComparison.OrdinalIgnoreCase)
            ? "its base branch takes changes from a merge queue only, which AgentSwarm does not use; merge it on GitHub."
            : $"GitHub refused: {refusal}";
    }

    /// <summary>The way GitHub offers the bot first, which only its GraphQL API tells, unless the repository no longer allows it.</summary>
    private async Task<string> MergeMethodAsync(string project, CancellationToken cancellationToken)
    {
        const string query =
            """
            query($owner: String!, $name: String!) {
              repository(owner: $owner, name: $name) {
                viewerDefaultMergeMethod mergeCommitAllowed squashMergeAllowed rebaseMergeAllowed
              }
            }
            """;
        var path = project.Split('/', 2);
        using var response = await _api.RequestAsync(HttpMethod.Post, _graphQl, new { query, variables = new { owner = path[0], name = path[^1] } }, cancellationToken);
        await _api.EnsureSuccessAsync(response, cancellationToken);

        // Errors come with status 200. Its names are in camel case, unlike those of the REST API.
        var answer = await _api.ReadAsync<System.Text.Json.Nodes.JsonNode>(response, cancellationToken);
        if (answer["data"]?["repository"] is not { } repository)
        {
            throw new ForgeException($"GitHub did not tell how {project} merges: {answer["errors"]?.ToJsonString()}");
        }

        var allowed = new[] { ("merge", "mergeCommitAllowed"), ("squash", "squashMergeAllowed"), ("rebase", "rebaseMergeAllowed") }
            .Where(m => (bool?)repository[m.Item2] == true)
            .Select(m => m.Item1)
            .ToList();
        var preferred = ((string?)repository["viewerDefaultMergeMethod"])?.ToLowerInvariant() ?? "merge";
        return allowed.Count == 0 || allowed.Contains(preferred) ? preferred : allowed[0];
    }

    public Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { state = "closed" }, cancellationToken);

    // GitHub keeps the comments of a pull request with those of its issue, under one number.
    public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        CommentAsync(project, number, body, cancellationToken);

    public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { body }, cancellationToken);

    public async Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken)
    {
        var projects = await _api.GetAllAsync<ProjectDto>(page => $"user/repos?per_page={PageSize}&page={page}", PageSize, cancellationToken);
        return projects
            .Where(p => p is { Archived: false, Permissions.Push: true })
            .Select(p => new ForgeProject(p.FullName, p.SshUrl, string.IsNullOrEmpty(p.DefaultBranch) ? "main" : p.DefaultBranch))
            .ToList();
    }

    public async Task<ForgeUser> GetUserAsync(CancellationToken cancellationToken)
    {
        var user = await UserAsync(cancellationToken);
        return new ForgeUser(
            string.IsNullOrWhiteSpace(user.Name) ? user.Login : user.Name.Trim(),
            string.IsNullOrWhiteSpace(user.Email) ? $"{user.Id}+{user.Login}@{_noReplyHost}" : user.Email);
    }

    private static IssueAssignee AssigneeOf(List<UserDto>? assignees, string login) => assignees switch
    {
        null or [] => IssueAssignee.Nobody,
        _ when assignees.Any(a => string.Equals(a.Login, login, StringComparison.OrdinalIgnoreCase)) => IssueAssignee.Master,
        _ => IssueAssignee.SomeoneElse,
    };

    private async Task<string> LoginAsync(CancellationToken cancellationToken) => (await UserAsync(cancellationToken)).Login;

    /// <summary>The user whose token the adapter holds, asked once.</summary>
    private async Task<UserDto> UserAsync(CancellationToken cancellationToken) =>
        _user ??= await _api.GetAsync<UserDto>("user", cancellationToken);

    private sealed record UserDto(long Id, string Login, string? Name, string? Email);

    private sealed record LabelDto(string Name);

    private sealed record PullLinkDto(string? Url);

    private sealed record IssueDto(long Number, string Title, string? Body, string HtmlUrl, string State, List<LabelDto>? Labels, List<UserDto>? Assignees, PullLinkDto? PullRequest);

    private sealed record BranchDto(string Ref);

    private sealed record PullDto(long Number, string HtmlUrl, string State, bool Merged, bool? Mergeable, BranchDto Head);

    private sealed record ReviewDto(long Id, UserDto? User, string State, string? Body, DateTimeOffset? SubmittedAt);

    private sealed record ReviewCommentDto(long Id, long? PullRequestReviewId, string? Path, long? Line, long? OriginalLine, string? Body);

    private sealed record PermissionDto(string Permission);

    private sealed record ProjectDto(string FullName, string SshUrl, string? DefaultBranch, bool Archived, PushDto? Permissions);

    private sealed record PushDto(bool Push);

    private sealed record RefusalDto(string? Message);
}
