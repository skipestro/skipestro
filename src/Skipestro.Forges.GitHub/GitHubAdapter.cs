using System.Net;
using System.Net.Http.Headers;

namespace Skipestro.Forges.GitHub;

/// <summary>Issues and pull requests on GitHub, or on a GitHub Enterprise Server, through its REST API.</summary>
public sealed class GitHubAdapter : IIssueTracker, IForge, IDisposable
{
    private const int PageSize = 100;
    private const int LongestTitle = 256;

    // The user name GitHub takes with any token.
    private const string GitUser = "x-access-token";

    // About ten seconds: how long a merge waits for GitHub to decide whether a fresh push can be merged.
    private const int MergeAttempts = 20;
    private static readonly TimeSpan MergeRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly ForgeHttpClient _api;
    private readonly Uri _site;
    private readonly GitHubApp? _app;
    private readonly GitSignIn? _user;
    private readonly string _graphQl;

    /// <param name="url">Where people open GitHub, e.g. <c>https://github.com</c>.</param>
    /// <param name="secret">A personal access token of the user the master acts as, or the private key of the app.</param>
    /// <param name="timeProvider">Tells when a limit on requests is over, and when the token of an app ends.</param>
    /// <param name="appId">The GitHub App the master acts as; null for a user.</param>
    /// <param name="handler">Answers in place of GitHub, for tests.</param>
    public GitHubAdapter(Uri url, string secret, TimeProvider timeProvider, string? appId = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        var root = new Uri(url.GetLeftPart(UriPartial.Authority) + "/");
        var isGitHubCom = root.Host is "github.com" or "www.github.com";
        _site = root;
        _graphQl = isGitHubCom ? "https://api.github.com/graphql" : new Uri(root, "api/graphql").AbsoluteUri;

        // Followed, the redirect of an issue that was moved to another repository would pass it off as one of this.
        var limited = new RateLimitHandler(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, timeProvider);
        HttpClient http;
        if (appId is null)
        {
            _user = new GitSignIn(root.GetLeftPart(UriPartial.Authority), GitUser, secret);
            http = Client(limited);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        else
        {
            _app = new GitHubApp(appId, secret, Client, limited, timeProvider);
            http = Client(new GitHubAppHandler(_app, limited));
        }

        _api = new ForgeHttpClient("GitHub", http);

        HttpClient Client(HttpMessageHandler through)
        {
            var client = new HttpClient(through) { BaseAddress = isGitHubCom ? new Uri("https://api.github.com/") : new Uri(root, "api/v3/") };
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

            // GitHub refuses requests without one.
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Skipestro", null));
            return client;
        }
    }

    public void Dispose()
    {
        _api.Dispose();
        _app?.Dispose();
    }

    public IssueAddress? FindAddress(string url) => IssueUrl.Read(_site, url);

    public async Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken)
    {
        var issues = await _api.GetAllAsync<IssueDto>(page => $"repos/{project}/issues?state=open&per_page={PageSize}&page={page}", PageSize, cancellationToken);

        // To GitHub every pull request is an issue too.
        return issues.Where(i => i.PullRequest is null).Select(Issue).ToList();
    }

    public async Task<SourceIssue?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken)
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
        return dto.PullRequest is null ? Issue(dto) : null;
    }

    private static SourceIssue Issue(IssueDto issue) =>
        new(issue.Number, issue.Title, issue.Body ?? "", issue.HtmlUrl, (issue.Labels ?? []).Select(l => l.Name).ToList(), issue.State == "open");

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
        var standing = await StandingAsync(await ReviewsAsync(project, number, cancellationToken), login => MayWriteAsync(project, login, cancellationToken));
        if (standing.Count == 0)
        {
            return [];
        }

        var comments = (await ReviewCommentsAsync(project, number, cancellationToken)).ToLookup(c => c.PullRequestReviewId);
        return standing
            .OrderBy(r => r.SubmittedAt)
            .Select(r => new ChangesRequested(
                r.Id,
                r.Body ?? "",
                comments[r.Id].Select(c => new ReviewComment(c.Id, c.Path ?? "", c.Line ?? c.OriginalLine, c.Body ?? "")).ToList()))
            .ToList();
    }

    public async Task<IReadOnlyList<PullRequestComment>> GetCommentsAsync(string project, long number, CancellationToken cancellationToken)
    {
        // GitHub keeps the comments of a pull request with those of its issue, under one number.
        var plain = await _api.GetAllAsync<CommentDto>(page => $"repos/{project}/issues/{number}/comments?per_page={PageSize}&page={page}", PageSize, cancellationToken);
        var reviews = (await ReviewsAsync(project, number, cancellationToken)).Where(r => r.SubmittedAt is not null).ToList();
        var onCode = reviews.Count == 0 ? [] : await ReviewCommentsAsync(project, number, cancellationToken);

        var rights = new Dictionary<string, bool>();
        var asked = (await StandingAsync(reviews, MayWrite)).Select(r => r.Id).ToHashSet();
        var all = new List<PullRequestComment>();
        foreach (var c in plain)
        {
            all.Add(new PullRequestComment($"comment-{c.Id}", c.User?.Login ?? "", c.CreatedAt, null, null, c.Body ?? "", await AuthorMayWrite(c.User)));
        }

        foreach (var r in reviews)
        {
            all.Add(new PullRequestComment($"review-{r.Id}", r.User?.Login ?? "", r.SubmittedAt!.Value, null, null, r.Body ?? "", await AuthorMayWrite(r.User), r.Id, asked.Contains(r.Id)));
        }

        foreach (var c in onCode)
        {
            all.Add(new PullRequestComment(
                $"line-{c.Id}",
                c.User?.Login ?? "",
                c.CreatedAt,
                c.Path,
                c.Line ?? c.OriginalLine,
                c.Body ?? "",
                await AuthorMayWrite(c.User),
                c.PullRequestReviewId,
                c.PullRequestReviewId is { } review && asked.Contains(review)));
        }

        return all.Where(c => !string.IsNullOrWhiteSpace(c.Body)).OrderBy(c => c.At).ToList();

        async Task<bool?> AuthorMayWrite(UserDto? user) => user is not null && await MayWrite(user.Login);

        async Task<bool> MayWrite(string login) =>
            rights.TryGetValue(login, out var known) ? known : rights[login] = await MayWriteAsync(project, login, cancellationToken);
    }

    private Task<List<ReviewDto>> ReviewsAsync(string project, long number, CancellationToken cancellationToken) =>
        _api.GetAllAsync<ReviewDto>(page => $"repos/{project}/pulls/{number}/reviews?per_page={PageSize}&page={page}", PageSize, cancellationToken);

    // Asked for by review, the comments would come without their lines.
    private Task<List<ReviewCommentDto>> ReviewCommentsAsync(string project, long number, CancellationToken cancellationToken) =>
        _api.GetAllAsync<ReviewCommentDto>(page => $"repos/{project}/pulls/{number}/comments?per_page={PageSize}&page={page}", PageSize, cancellationToken);

    /// <summary>The reviews that ask for changes, of people with write access who have not approved since.</summary>
    private static async Task<List<ReviewDto>> StandingAsync(IEnumerable<ReviewDto> reviews, Func<string, Task<bool>> mayWrite)
    {
        var standing = new List<ReviewDto>();
        foreach (var reviewer in reviews.Where(r => r is { User: not null, SubmittedAt: not null }).GroupBy(r => r.User!.Login))
        {
            // GitHub leaves a review as it was when its reviewer approves later.
            var approved = reviewer.Where(r => r.State == "APPROVED").Max(r => r.SubmittedAt);
            var asking = reviewer.Where(r => r.State == "CHANGES_REQUESTED" && (approved is null || r.SubmittedAt > approved)).ToList();
            if (asking.Count > 0 && await mayWrite(reviewer.Key))
            {
                standing.AddRange(asking);
            }
        }

        return standing;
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
            ? "its base branch takes changes from a merge queue only, which Skipestro does not use; merge it on GitHub."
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

    public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Post, $"repos/{project}/issues/{number}/comments", new { body }, cancellationToken);

    public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        _api.SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { body }, cancellationToken);

    /// <summary>As an app their addresses are for HTTPS, since it gives the workers tokens for that; a user's are for the workers' own SSH keys.</summary>
    public async Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken)
    {
        var projects = await (_app is null
            ? _api.GetAllAsync<ProjectDto>(page => $"user/repos?per_page={PageSize}&page={page}", PageSize, cancellationToken)
            : InstalledAsync(_app, cancellationToken));
        return projects
            .Where(p => !p.Archived && (_app is not null || p.Permissions?.Push == true))
            .Select(p => new ForgeProject(p.FullName, _app is null ? p.SshUrl : p.CloneUrl, string.IsNullOrEmpty(p.DefaultBranch) ? "main" : p.DefaultBranch))
            .ToList();
    }

    public async Task<GitSignIn?> SignInToGitAsync(string project, CancellationToken cancellationToken) =>
        _app is null ? null : new GitSignIn(_site.GetLeftPart(UriPartial.Authority), GitUser, await _app.RepositoryTokenAsync(project, cancellationToken));

    public async Task<GitRemote> GetGitRemoteAsync(string project, CancellationToken cancellationToken) =>
        new(new Uri(_site, $"{project}.git").AbsoluteUri, await SignInToGitAsync(project, cancellationToken) ?? _user);

    /// <summary>The repositories the app is installed for. Of each GitHub says that the app may not push, whatever its rights.</summary>
    private async Task<List<ProjectDto>> InstalledAsync(GitHubApp app, CancellationToken cancellationToken)
    {
        await app.EnsureRightsAsync(cancellationToken);
        var all = new List<ProjectDto>();
        for (var page = 1; ; page++)
        {
            var batch = (await _api.GetAsync<InstalledDto>($"installation/repositories?per_page={PageSize}&page={page}", cancellationToken)).Repositories;
            all.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return all;
            }
        }
    }

    private sealed record InstalledDto(List<ProjectDto> Repositories);

    private sealed record UserDto(long Id, string Login);

    private sealed record LabelDto(string Name);

    private sealed record PullLinkDto(string? Url);

    private sealed record IssueDto(long Number, string Title, string? Body, string HtmlUrl, string State, List<LabelDto>? Labels, PullLinkDto? PullRequest);

    private sealed record BranchDto(string Ref);

    private sealed record PullDto(long Number, string HtmlUrl, string State, bool Merged, bool? Mergeable, BranchDto Head);

    private sealed record ReviewDto(long Id, UserDto? User, string State, string? Body, DateTimeOffset? SubmittedAt);

    private sealed record ReviewCommentDto(long Id, UserDto? User, long? PullRequestReviewId, string? Path, long? Line, long? OriginalLine, string? Body, DateTimeOffset CreatedAt);

    private sealed record CommentDto(long Id, UserDto? User, string? Body, DateTimeOffset CreatedAt);

    private sealed record PermissionDto(string Permission);

    private sealed record ProjectDto(string FullName, string SshUrl, string CloneUrl, string? DefaultBranch, bool Archived, PushDto? Permissions);

    private sealed record PushDto(bool Push);

    private sealed record RefusalDto(string? Message);
}
