using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AgentSwarm.Forges.GitHub;

namespace AgentSwarm.Forges.IntegrationTests;

/// <summary>
/// The GitHub adapter against github.com itself, in the repository <c>TestRepo</c> the user of the token may push to. Branches
/// are deleted again; issues and pull requests can only be closed.
/// </summary>
/// <remarks>Reviews that ask for changes are left out: GitHub takes none from a pull request's own author, the only user here.</remarks>
[Trait("Forge", "GitHub")]
public sealed class GitHubAdapterTests : IAsyncLifetime
{
    private const string TokenVariable = "AGENTSWARM_GITHUB_TOKEN";

    private readonly string _prefix = $"agentswarm-test/{Guid.NewGuid():N}";
    private readonly List<string> _branches = [];
    private readonly List<long> _issues = [];
    private readonly List<long> _pulls = [];
    private GitHubAdapter? _adapter;
    private HttpClient? _http;
    private ForgeProject? _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GitHubAdapter Adapter => _adapter!;

    private HttpClient Http => _http!;

    private string Project => _project!.Project;

    public async ValueTask InitializeAsync()
    {
        // One set after the terminal was opened is found too.
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        if (string.IsNullOrEmpty(token) && OperatingSystem.IsWindows())
        {
            token = Environment.GetEnvironmentVariable(TokenVariable, EnvironmentVariableTarget.User);
        }

        Assert.SkipWhen(string.IsNullOrEmpty(token), $"Set {TokenVariable} to a token of the bot on GitHub.");
        _adapter = new GitHubAdapter(new Uri("https://github.com"), token!, TimeProvider.System);
        _http = new HttpClient { BaseAddress = new Uri("https://api.github.com/") };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgentSwarm", null));
        _project = Assert.Single(await _adapter.GetProjectsAsync(Ct), p => p.Project.EndsWith("/TestRepo", StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pull in _pulls)
        {
            using var closed = await Http.PatchAsJsonAsync(Api($"pulls/{pull}"), new { state = "closed" });
        }

        foreach (var issue in _issues)
        {
            using var closed = await Http.PatchAsJsonAsync(Api($"issues/{issue}"), new { state = "closed" });
        }

        foreach (var branch in _branches)
        {
            using var deleted = await Http.DeleteAsync(Api($"git/refs/heads/{branch}"));
        }

        _adapter?.Dispose();
        _http?.Dispose();
    }

    [Fact]
    public async Task Issue_is_found_assigned_told_and_closed()
    {
        var number = (long)(await PostAsync("issues", new { title = "AgentSwarm test", body = "Closed by the test." }))["number"]!;
        _issues.Add(number);

        var found = await ListedAsync(number);
        Assert.Equal(("AgentSwarm test", "Closed by the test.", IssueAssignee.Nobody), (found.Title, found.Body, found.Assignee));

        await Adapter.AssignAsync(Project, number, Ct);
        await Adapter.CommentAsync(Project, number, "Taken.", Ct);
        Assert.Equal(new IssueStatus(true, IssueAssignee.Master), await Adapter.GetIssueAsync(Project, number, Ct));

        await Adapter.CloseIssueAsync(Project, number, Ct);
        await Adapter.CloseIssueAsync(Project, number, Ct);
        Assert.Equal(new IssueStatus(false, IssueAssignee.Master), await Adapter.GetIssueAsync(Project, number, Ct));
        Assert.Null(await Adapter.GetIssueAsync(Project, 1_000_000_000, Ct));
    }

    [Fact]
    public async Task Pull_request_is_created_once_and_merged_at_the_reported_commit_only()
    {
        var target = await BranchAsync("target");
        var (branch, commit) = await CommitAsync("change", "one");
        var pull = await OpenAsync(branch, target);
        Assert.Equal(pull, await Adapter.FindOrCreatePullRequestAsync(Project, branch, target, "Again", "", Ct));
        Assert.DoesNotContain(await Adapter.FetchOpenAsync(Project, Ct), i => i.Number == pull.Number);

        var status = await Adapter.GetPullRequestAsync(Project, pull.Number, Ct);
        Assert.Equal((PullRequestState.Open, 0), (status.State, status.ChangeRequests.Count));
        await Adapter.UpdatePullRequestBodyAsync(Project, pull.Number, "Another body.", Ct);

        Assert.Contains("GitHub refused", await Adapter.MergePullRequestAsync(Project, pull.Number, new string('0', 40), Ct), StringComparison.Ordinal);
        Assert.Null(await Adapter.MergePullRequestAsync(Project, pull.Number, commit, Ct));
        Assert.Equal(PullRequestState.Merged, (await Adapter.GetPullRequestAsync(Project, pull.Number, Ct)).State);
    }

    [Fact]
    public async Task Conflicting_pull_request_is_refused_and_closed_without_merging()
    {
        var target = await BranchAsync("target");
        var (first, commit) = await CommitAsync("first", "one");
        var (second, other) = await CommitAsync("second", "two");
        var merged = await OpenAsync(first, target);
        var conflicting = await OpenAsync(second, target);
        Assert.Null(await Adapter.MergePullRequestAsync(Project, merged.Number, commit, Ct));

        // Until GitHub has seen the merge it may still find no conflict; it then refuses in words of its own.
        Assert.NotNull(await Adapter.MergePullRequestAsync(Project, conflicting.Number, other, Ct));

        await Adapter.CommentPullRequestAsync(Project, conflicting.Number, "Declined.", Ct);
        await Adapter.ClosePullRequestAsync(Project, conflicting.Number, Ct);
        Assert.Equal(PullRequestState.ClosedWithoutMerge, (await Adapter.GetPullRequestAsync(Project, conflicting.Number, Ct)).State);
    }

    private Uri Api(string path) => new($"repos/{Project}/{path}", UriKind.Relative);

    private async Task<PullRequest> OpenAsync(string branch, string target)
    {
        var pull = await Adapter.FindOrCreatePullRequestAsync(Project, branch, target, "AgentSwarm test", "Closed by the test.", Ct);
        _pulls.Add(pull.Number);
        return pull;
    }

    /// <summary>The issue as it is among the open ones, a list that may lag behind what was just written.</summary>
    private async Task<SourceIssue> ListedAsync(long number)
    {
        for (var attempt = 1; ; attempt++)
        {
            if ((await Adapter.FetchOpenAsync(Project, Ct)).FirstOrDefault(i => i.Number == number) is { } found)
            {
                return found;
            }

            Assert.True(attempt < 20, $"Issue {number} is not among the open ones.");
            await Task.Delay(500, Ct);
        }
    }

    /// <summary>A new branch at the head of the default one.</summary>
    private async Task<string> BranchAsync(string name)
    {
        var branch = $"{_prefix}/{name}";
        var head = await Http.GetFromJsonAsync<JsonNode>(Api($"git/ref/heads/{_project!.DefaultBranch}"), Ct);
        await PostAsync("git/refs", new { @ref = $"refs/heads/{branch}", sha = (string)head!["object"]!["sha"]! });
        _branches.Add(branch);
        return branch;
    }

    /// <summary>A new branch with a commit that writes one file, the same for every branch of a test.</summary>
    private async Task<(string Branch, string Commit)> CommitAsync(string name, string content)
    {
        var branch = await BranchAsync(name);
        var body = new { message = "AgentSwarm test", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)), branch };
        using var response = await Http.PutAsJsonAsync(Api($"contents/{_prefix}.txt"), body, Ct);
        return (branch, (string)(await ReadAsync(response))["commit"]!["sha"]!);
    }

    private async Task<JsonNode> PostAsync(string path, object body)
    {
        using var response = await Http.PostAsJsonAsync(Api(path), body, Ct);
        return await ReadAsync(response);
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.RequestMessage?.RequestUri}: {text}");
        return JsonNode.Parse(text)!;
    }
}
