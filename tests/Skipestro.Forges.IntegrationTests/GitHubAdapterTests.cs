using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Forges.GitHub;
using Skipestro.Master;
using Skipestro.Master.Diffs;
using Skipestro.Master.Forges;
using Skipestro.Master.Tests;
using Skipestro.Messaging.Sqlite;
using Skipestro.Tests.Shared;
using Skipestro.Worker;
using Skipestro.Worker.Workspaces;

namespace Skipestro.Forges.IntegrationTests;

/// <summary>
/// The GitHub adapter against github.com itself, in the repository <c>TestRepo</c> the bot may push to. Branches
/// are deleted again; issues and pull requests can only be closed.
/// </summary>
/// <remarks>Reviews that ask for changes are left out: GitHub takes none from a pull request's own author, the only one here.</remarks>
[Trait("Forge", "GitHub")]
public sealed class GitHubAdapterTests : IAsyncLifetime
{
    private const string TokenVariable = "SKIPESTRO_GITHUB_TOKEN";
    private const string AppVariable = "SKIPESTRO_GITHUB_APP_ID";
    private const string AppKeyVariable = "SKIPESTRO_GITHUB_APP_KEY_FILE";

    private readonly string _prefix = $"skipestro-test/{Guid.NewGuid():N}";
    private readonly List<string> _branches = [];
    private readonly List<long> _issues = [];
    private readonly List<long> _pulls = [];
    private GitHubAdapter? _adapter;
    private HttpClient? _http;
    private GitHubApp? _app;
    private ForgeProject? _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GitHubAdapter Adapter => _adapter!;

    private HttpClient Http => _http!;

    private string Project => _project!.Project;

    public async ValueTask InitializeAsync()
    {
        var (token, app, keyFile) = (Variable(TokenVariable), Variable(AppVariable), Variable(AppKeyVariable));
        Assert.SkipWhen(
            token is null && (app is null || keyFile is null),
            $"Set {AppVariable} and {AppKeyVariable} to a GitHub App and the file of its private key, or {TokenVariable} to the token of a user.");
        if (app is not null && keyFile is not null)
        {
            var key = await File.ReadAllTextAsync(keyFile, Ct);
            _adapter = new GitHubAdapter(new Uri("https://github.com"), key, TimeProvider.System, app);
            _app = new GitHubApp(app, key, Client, new HttpClientHandler(), TimeProvider.System);
            _http = Client(new GitHubAppHandler(_app, new HttpClientHandler()));
        }
        else
        {
            _adapter = new GitHubAdapter(new Uri("https://github.com"), token!, TimeProvider.System);
            _http = Client(new HttpClientHandler());
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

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
        _app?.Dispose();
    }

    [Fact]
    public async Task Issue_is_found_told_and_closed()
    {
        var number = (long)(await PostAsync("issues", new { title = "Skipestro test", body = "Closed by the test." }))["number"]!;
        _issues.Add(number);

        var found = await ListedAsync(number);
        Assert.Equal(("Skipestro test", "Closed by the test."), (found.Title, found.Body));
        Assert.Equal(new IssueAddress(Project, number), Adapter.FindAddress(found.Url));

        await Adapter.CommentAsync(Project, number, "Taken.", Ct);
        Assert.True((await Adapter.GetIssueAsync(Project, number, Ct))!.Open);

        await Adapter.CloseIssueAsync(Project, number, Ct);
        await Adapter.CloseIssueAsync(Project, number, Ct);
        Assert.False((await Adapter.GetIssueAsync(Project, number, Ct))!.Open);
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
        Assert.Null(await Adapter.GetIssueAsync(Project, pull.Number, Ct));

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

    [Fact]
    public async Task Worker_clones_and_pushes_with_a_token_of_the_app_that_does_nothing_else()
    {
        Assert.SkipWhen(_app is null, $"Only an app gives out tokens for git: set {AppVariable} and {AppKeyVariable}.");
        using var folder = new TempGitRepository();
        var signIns = new SignIns(Adapter, Project);
        var manager = new GitWorkspaceManager(
            Options.Create(new WorkerOptions { Id = "w1", WorkspaceRoot = folder.WorkspaceRoot, Repositories = { ["app"] = new RepositoryAccess { SshKeyPath = "" } } }), signIns);
        var branch = $"{_prefix}/git";
        var repository = new TaskRepository("app", $"https://github.com/{Project}.git", _project!.DefaultBranch, branch);

        var workspace = await manager.PrepareAsync(repository, "t1", Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "skipestro-test.txt"), "test\n", Ct);
        TempGitRepository.Run(workspace.Path, "add", "--all");
        TempGitRepository.Run(workspace.Path, "commit", "--quiet", "-m", "test: push with a token");
        _branches.Add(branch);
        var change = await manager.PushAsync(workspace, Ct);

        using var pushed = await Http.GetAsync(Api($"git/ref/heads/{branch}"), Ct);
        Assert.Equal(change!.CommitSha, (string?)(await ReadAsync(pushed))["object"]!["sha"]);

        using var other = Client(new HttpClientHandler());
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signIns.Last!.Password);
        using var issue = await other.PostAsJsonAsync(Api("issues"), new { }, Ct);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, issue.StatusCode);
    }

    [Fact]
    public async Task Master_reads_a_pull_request_into_its_own_clone_even_without_the_branch()
    {
        var target = await BranchAsync("target");
        var (branch, commit) = await CommitAsync("change", "one");
        var pull = await OpenAsync(branch, target);
        using (var deleted = await Http.DeleteAsync(Api($"git/refs/heads/{branch}"), Ct))
        {
            Assert.True(deleted.IsSuccessStatusCode);
        }

        using var folder = new TempGitRepository();
        var catalog = new MasterOptions { Repositories = { ["app"] = new CatalogRepository { Forge = "github", Project = Project } } };
        var clones = new GitClones(
            new SqliteDatabase(Path.Combine(folder.Root, "master.db")),
            new FakeCatalog(catalog),
            new FakeForges([new ForgeRepository("app", catalog.Repositories["app"], Project, Adapter, Adapter)]),
            null!,
            Options.Create(catalog),
            NullLogger<GitClones>.Instance);
        await clones.FetchAsync(new PushedCommit("app", branch, target, commit, pull.Number), Ct);

        var names = await clones.ReadAsync("app", ["diff", "--name-only", $"{GitClones.BaseRef(target)}...{commit}"], Ct);
        Assert.Equal($"{_prefix}.txt", names.Trim());
    }

    /// <summary>What the master does for the worker, without NATS between them.</summary>
    private sealed class SignIns(GitHubAdapter adapter, string project) : IGitSignIns
    {
        public Worker.Workspaces.GitSignIn? Last { get; private set; }

        public async Task<Worker.Workspaces.GitSignIn?> FindAsync(string taskId, string repository, string remoteUrl, CancellationToken cancellationToken)
        {
            var given = (await adapter.SignInToGitAsync(project, cancellationToken))!;
            return Last = new Worker.Workspaces.GitSignIn(given.Site, given.UserName, given.Password);
        }
    }

    private static HttpClient Client(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Skipestro", null));
        return client;
    }

    /// <summary>One set after the terminal was opened is found too.</summary>
    private static string? Variable(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null;

    private Uri Api(string path) => new($"repos/{Project}/{path}", UriKind.Relative);

    private async Task<PullRequest> OpenAsync(string branch, string target)
    {
        var pull = await Adapter.FindOrCreatePullRequestAsync(Project, branch, target, "Skipestro test", "Closed by the test.", Ct);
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
        var body = new { message = "Skipestro test", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)), branch };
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
