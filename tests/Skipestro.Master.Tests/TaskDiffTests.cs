using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Forges;
using Skipestro.Master.Diffs;
using Skipestro.Master.Forges;
using Skipestro.Master.Tasks;
using Skipestro.Master.Tunnels;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;

namespace Skipestro.Master.Tests;

/// <summary>The diff of a task from the master's own clone, with a repository on disk as the remote.</summary>
public sealed class TaskDiffTests : IAsyncLifetime
{
    private readonly TempGitRepository _remote = new();
    private TestDatabase _db = null!;
    private TunnelKey _key = null!;
    private string _task = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => Path.GetDirectoryName(_db.Database.FilePath)!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        _task = (await new TaskStore(_db.Database, TimeProvider.System).CreateDraftAsync(TaskTarget.Alone("app"), "Task", "", null, null, Ct)).Id;
        _remote.Git("checkout", "--quiet", "-b", "agent/t1");
    }

    public async ValueTask DisposeAsync()
    {
        // Git makes its objects read-only, which Windows does not delete.
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).Where(f => f.Contains("clones", StringComparison.Ordinal)))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _key?.Dispose();
        await _db.DisposeAsync();
        _remote.Dispose();
    }

    [Fact]
    public async Task Shows_what_the_branch_changed_since_it_left_its_base()
    {
        _remote.CommitFile("agent/t1", "README.md", "# test\n\ttabbed\nпривет\n");
        _remote.CommitFile("agent/t1", "имя с пробелом.txt", "one\r\ntwo");
        _remote.CommitFile("agent/t1", "picture.bin", "a\0b");
        _remote.CommitFile(_remote.DefaultBranch, "elsewhere.txt", "not of the task\n");
        var commit = await PushedAsync();
        var diff = Diff();

        var shown = (await diff.ListAsync(_task, "app", Ct))!;

        Assert.Equal(commit, shown.CommitSha);
        Assert.Equal(
            [
                new DiffFile("README.md", "M", 2, 0, false),
                new DiffFile("picture.bin", "A", 0, 0, true),
                new DiffFile("имя с пробелом.txt", "A", 2, 0, false),
            ],
            shown.Files);
        Assert.Equal(
            [new DiffRow("@", null, "@@ -1 +1,3 @@"), new DiffRow(" ", 1, "# test"), new DiffRow("+", 2, "\ttabbed"), new DiffRow("+", 3, "привет")],
            await diff.ReadAsync(_task, "app", commit, "README.md", Ct));
        Assert.Equal(
            [new DiffRow("@", null, "@@ -0,0 +1,2 @@"), new DiffRow("+", 1, "one"), new DiffRow("+", 2, "two"), new DiffRow("", null, "No newline at end of file")],
            await diff.ReadAsync(_task, "app", commit, "имя с пробелом.txt", Ct));
        Assert.Equal([new DiffRow("", null, "A binary file.")], await diff.ReadAsync(_task, "app", commit, "picture.bin", Ct));
    }

    [Fact]
    public async Task Another_push_is_fetched_and_the_earlier_commit_no_longer_shown()
    {
        _remote.CommitFile("agent/t1", "a.txt", "a\n");
        var first = await PushedAsync();
        var diff = Diff();
        await diff.ListAsync(_task, "app", Ct);
        _remote.CommitFile("agent/t1", "b.txt", "b\n");
        var second = await PushedAsync();

        var shown = (await diff.ListAsync(_task, "app", Ct))!;

        Assert.Equal((second, 2), (shown.CommitSha, shown.Files.Count));
        Assert.Null(await diff.ReadAsync(_task, "app", first, "a.txt", Ct));
    }

    [Fact]
    public async Task Nothing_is_shown_of_a_repository_the_task_pushed_nothing_to()
    {
        Assert.Null(await Diff().ListAsync(_task, "app", Ct));
        Assert.False(Directory.Exists(Path.Combine(Folder, "clones")));
    }

    [Fact]
    public async Task Commit_of_a_deleted_branch_is_found_by_its_pull_request()
    {
        _remote.CommitFile("agent/t1", "a.txt", "a\n");
        var commit = await PushedAsync(pullRequest: 7);
        _remote.Git("update-ref", "refs/pull/7/head", commit);
        _remote.Git("checkout", "--quiet", _remote.DefaultBranch);
        _remote.Git("branch", "-D", "agent/t1");

        Assert.Equal(["a.txt"], (await Diff().ListAsync(_task, "app", Ct))!.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Commit_that_is_nowhere_any_more_is_told()
    {
        await PushedAsync(commit: new string('a', 40));

        var failure = await Assert.ThrowsAsync<GitException>(() => Diff().ListAsync(_task, "app", Ct));

        Assert.Equal("The commit aaaaaaaaaa is no longer on agent/t1.", failure.Message);
    }

    [Fact]
    public async Task What_was_fetched_is_shown_while_the_remote_is_away()
    {
        _remote.CommitFile("agent/t1", "a.txt", "a\n");
        await PushedAsync();
        await Diff().ListAsync(_task, "app", Ct);

        Assert.Single((await Diff(url: Path.Combine(_remote.Root, "gone")).ListAsync(_task, "app", Ct))!.Files);
        await PushedAsync(commit: new string('a', 40));
        await Assert.ThrowsAsync<GitException>(() => Diff(url: Path.Combine(_remote.Root, "gone")).ListAsync(_task, "app", Ct));
    }

    [Fact]
    public async Task Repository_on_a_forge_is_read_from_the_forge()
    {
        _remote.CommitFile("agent/t1", "a.txt", "a\n");
        await PushedAsync();
        var repository = new CatalogRepository { Url = "ssh://git@for-the-workers/team/app.git", BaseBranch = _remote.DefaultBranch, Forge = "forge", Project = "team/app" };
        var forge = new ReadableForge(_remote.RepositoryPath);

        var shown = await Diff(repository.Url, new ForgeRepository("app", repository, "team/app", null!, forge)).ListAsync(_task, "app", Ct);

        Assert.Single(shown!.Files);
        Assert.Equal("team/app", forge.Asked);
    }

    [Fact]
    public async Task Server_that_does_not_know_the_master_is_told_its_key()
    {
        await PushedAsync(commit: new string('a', 40));

        var failure = await Assert.ThrowsAsync<GitException>(() => Diff("ssh://git@denied/team/app.git").ListAsync(_task, "app", Ct));

        Assert.Contains("Permission denied (publickey)", failure.Message, StringComparison.Ordinal);
        Assert.EndsWith("let the master's key read the repository: ssh-ed25519 AAAAfake skipestro-master", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ssh://git@host/team/app.git", true)]
    [InlineData("git@host:team/app.git", true)]
    [InlineData("https://host/team/app.git", false)]
    [InlineData(@"C:\repositories\app", false)]
    [InlineData("/srv/app.git", false)]
    public void Address_reached_by_ssh_is_told_from_others(string url, bool ssh) => Assert.Equal(ssh, TunnelPorts.IsSsh(url));

    [Fact]
    public void Lines_are_numbered_as_in_the_file_they_are_in()
    {
        var rows = DiffText.Rows("diff --git a/a b/a\n--- a/a\n+++ b/a\n@@ -3,3 +3,3 @@ void M()\n kept\n-old\n+new\n\n@@ -20 +20,0 @@\n---gone\n");

        Assert.Equal(
            [("@", null), (" ", 3), ("-", 4), ("+", 4), (" ", 5), ("@", null), ("-", 20)],
            rows.Select(r => (r.Kind, r.Number)));
        Assert.Equal("--gone", rows[^1].Text);
    }

    [Fact]
    public void Diff_of_an_endless_file_is_cut()
    {
        var rows = DiffText.Rows("@@ -0,0 +1,30000 @@\n" + string.Concat(Enumerable.Repeat("+x\n", 30_000)));

        Assert.Equal((DiffText.MaxLines + 1, "Only the first 20000 lines are shown."), (rows.Count, rows[^1].Text));
    }

    private TaskDiff Diff(string? url = null, ForgeRepository? onForge = null)
    {
        var ssh = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Skipestro.FakeSsh.exe" : "Skipestro.FakeSsh");
        var options = Options.Create(new MasterOptions
        {
            Repositories = { ["app"] = new CatalogRepository { Url = url ?? _remote.RepositoryPath, BaseBranch = _remote.DefaultBranch } },
            Tunnels = { SshCommand = ssh, SshKeygenCommand = ssh },
        });
        var catalog = new FakeCatalog(options.Value);
        _key ??= new TunnelKey(_db.Database, options);
        return new TaskDiff(
            _db.Database,
            catalog,
            new GitClones(_db.Database, catalog, new FakeForges(onForge is null ? [] : [onForge]), _key, options, NullLogger<GitClones>.Instance));
    }

    /// <summary>Records a push of the task, of what its branch is at unless a commit is given.</summary>
    private async Task<string> PushedAsync(string? commit = null, long? pullRequest = null)
    {
        commit ??= _remote.Git("rev-parse", "agent/t1");
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync(
            """
            INSERT OR REPLACE INTO task_changes (task_id, repository, branch, commit_sha, updated_at, pr_number)
            VALUES (@_task, 'app', 'agent/t1', @commit, '', @pullRequest)
            """,
            new { _task, commit, pullRequest });
        return commit;
    }

    /// <summary>A forge that is only asked where git reads a project.</summary>
    private sealed class ReadableForge(string url) : IForge
    {
        public string? Asked { get; private set; }

        public Task<GitRemote> GetGitRemoteAsync(string project, CancellationToken cancellationToken)
        {
            Asked = project;
            return Task.FromResult(new GitRemote(url, null));
        }

        public Task<PullRequest> FindOrCreatePullRequestAsync(string project, string head, string baseBranch, string title, string body, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<PullRequestComment>> GetCommentsAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
