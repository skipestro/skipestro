using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSwarm.Forges.Forgejo;

/// <summary>Issues and pull requests of one Forgejo instance, through its REST API.</summary>
public sealed class ForgejoAdapter : IIssueTracker, IForge, IDisposable
{
    private const int PageSize = 50;

    // About ten seconds: how long a merge waits for Forgejo to decide whether a fresh push can be merged.
    private const int MergeAttempts = 20;
    private static readonly TimeSpan MergeRetryDelay = TimeSpan.FromMilliseconds(500);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private UserDto? _user;

    public ForgejoAdapter(Uri baseUrl, string token, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(baseUrl, "api/v1/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", token);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken)
    {
        var login = await LoginAsync(cancellationToken);
        var issues = new List<SourceIssue>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<IssueDto>>(
                $"repos/{project}/issues?state=open&type=issues&page={page}&limit={PageSize}",
                cancellationToken);
            issues.AddRange(batch.Select(i => new SourceIssue(i.Number, i.Title, i.Body ?? "", i.HtmlUrl, AssigneeOf(i.Assignees, login), (i.Labels ?? []).Select(l => l.Name).ToList())));
            if (batch.Count < PageSize)
            {
                return issues;
            }
        }
    }

    public async Task<IssueStatus?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken)
    {
        using var response = await RequestAsync(HttpMethod.Get, $"repos/{project}/issues/{issue}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var dto = await ReadAsync<IssueStatusDto>(response, cancellationToken);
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
        await SendAsync(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { assignees = new[] { await LoginAsync(cancellationToken) } }, cancellationToken);

    public Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"repos/{project}/issues/{issue}/comments", new { body }, cancellationToken);

    public Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Patch, $"repos/{project}/issues/{issue}", new { state = "closed" }, cancellationToken);

    public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { body }, cancellationToken);

    public async Task<PullRequest> FindOrCreatePullRequestAsync(
        string project,
        string head,
        string baseBranch,
        string title,
        string body,
        CancellationToken cancellationToken)
    {
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<PullDto>>($"repos/{project}/pulls?state=open&page={page}&limit={PageSize}", cancellationToken);
            if (batch.FirstOrDefault(p => p.Head.Ref == head) is { } found)
            {
                return new PullRequest(found.Number, found.HtmlUrl);
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        var created = await SendAsync<PullDto>(
            HttpMethod.Post,
            $"repos/{project}/pulls",
            new { head, @base = baseBranch, title, body },
            cancellationToken);
        return new PullRequest(created.Number, created.HtmlUrl);
    }

    public async Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken)
    {
        var pull = await GetAsync<PullDto>($"repos/{project}/pulls/{number}", cancellationToken);
        var state = pull switch
        {
            { Merged: true } => PullRequestState.Merged,
            { State: "closed" } => PullRequestState.ClosedWithoutMerge,
            _ => PullRequestState.Open,
        };

        var reviews = new List<ReviewDto>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ReviewDto>>($"repos/{project}/pulls/{number}/reviews?page={page}&limit={PageSize}", cancellationToken);
            reviews.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        // Official is the decision of one whose word counts, which takes the right to write; the bot may not ask for the rights of
        // others. A reviewer's next decision, an approval too, has Forgejo dismiss the one before.
        var requests = new List<ChangesRequested>();
        foreach (var review in reviews.Where(r => r is { State: "REQUEST_CHANGES", Official: true, Dismissed: false }).OrderBy(r => r.Id))
        {
            var comments = await GetAsync<List<ReviewCommentDto>>($"repos/{project}/pulls/{number}/reviews/{review.Id}/comments", cancellationToken);
            requests.Add(new ChangesRequested(
                review.Id,
                review.Body ?? "",
                comments.Select(c => new ReviewComment(c.Id, c.Path ?? "", c.Position is > 0 ? c.Position : c.OriginalPosition, c.Body ?? "")).ToList()));
        }

        return new PullRequestStatus(state, requests);
    }

    public async Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken)
    {
        var repository = await GetAsync<RepositoryDto>($"repos/{project}", cancellationToken);
        var body = new Dictionary<string, object>
        {
            ["Do"] = repository.DefaultMergeStyle is { Length: > 0 } style ? style : "merge",
            ["head_commit_id"] = headCommit,
            ["delete_branch_after_merge"] = repository.DefaultDeleteBranchAfterMerge,
        };
        for (var attempt = 1; ; attempt++)
        {
            using var response = await RequestAsync(HttpMethod.Post, $"repos/{project}/pulls/{number}/merge", body, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict))
            {
                await EnsureSuccessAsync(response, cancellationToken);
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
        SendAsync(HttpMethod.Patch, $"repos/{project}/pulls/{number}", new { state = "closed" }, cancellationToken);

    // Forgejo keeps the comments of a pull request with those of its issue, under one number.
    public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) =>
        CommentAsync(project, number, body, cancellationToken);

    public void Dispose() => _http.Dispose();

    public async Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken)
    {
        var projects = new List<ForgeProject>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProjectDto>>($"user/repos?page={page}&limit={PageSize}", cancellationToken);
            projects.AddRange(batch
                .Where(p => p is { Archived: false, Permissions.Push: true })
                .Select(p => new ForgeProject(p.FullName, p.SshUrl, string.IsNullOrEmpty(p.DefaultBranch) ? "main" : p.DefaultBranch)));
            if (batch.Count < PageSize)
            {
                return projects;
            }
        }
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
        _user ??= await GetAsync<UserDto>("user", cancellationToken);

    private Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) => SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    private async Task SendAsync(HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var response = await RequestAsync(method, path, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var response = await RequestAsync(method, path, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    /// <summary>Sends a request and returns whatever the forge answers; only no answer at all is a failure here.</summary>
    private async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ForgeException($"Forgejo could not be reached for {method} {path}: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // How HttpClient reports its own timeout.
            throw new ForgeException($"Forgejo did not answer {method} {path} in time.", ex);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new JsonException("The answer is null.");
        }
        catch (JsonException ex)
        {
            // A proxy in front of the forge may answer with a page of its own.
            throw new ForgeException($"Forgejo's answer to {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} cannot be read: {ex.Message}", ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new ForgeException($"Forgejo answered {(int)response.StatusCode} to {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri}: {text}")
            {
                RetryAfter = response.Headers.RetryAfter?.Delta,
            };
        }
    }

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
