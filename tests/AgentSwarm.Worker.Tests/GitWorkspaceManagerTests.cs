using AgentSwarm.Contracts;
using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker.Workspaces;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class GitWorkspaceManagerTests : IDisposable
{
    private readonly TempGitRepository _remote = new();
    private readonly GitWorkspaceManager _manager;

    public GitWorkspaceManagerTests()
    {
        _manager = Manager(_remote.WorkspaceRoot);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Working_copy_is_a_worktree_of_the_cached_clone_on_the_task_branch()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);

        Assert.Equal("agent/t1", workspace.Branch);
        Assert.Equal(_manager.TaskPath("t1"), workspace.Path);
        Assert.True(File.Exists(Path.Combine(workspace.Path, "README.md")));
        Assert.True(Directory.Exists(Path.Combine(_remote.WorkspaceRoot, "cache", "app.git")));
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
    }

    [Fact]
    public async Task New_task_starts_from_the_fresh_base_branch()
    {
        await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        _remote.CommitFile(_remote.DefaultBranch, "later.txt", "pushed by someone else");

        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository() with { Branch = "agent/t2" }, "t2", Ct);

        Assert.True(File.Exists(Path.Combine(workspace.Path, "later.txt")));
    }

    [Fact]
    public async Task Preparing_again_reuses_the_worktree_and_keeps_its_changes()
    {
        var first = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        await File.WriteAllTextAsync(Path.Combine(first.Path, "work.txt"), "in progress", Ct);

        var second = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);

        Assert.Equal(first, second);
        Assert.True(await _manager.HasUncommittedChangesAsync(second, Ct));
    }

    [Fact]
    public async Task Committed_work_is_pushed_to_the_task_branch_on_the_remote()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");

        var change = await _manager.PushAsync(workspace, Ct);

        Assert.NotNull(change);
        Assert.Equal("app", change.Repository);
        Assert.Equal("agent/t1", change.Branch);
        Assert.Equal(_remote.Git("rev-parse", "agent/t1"), change.CommitSha);
        Assert.False(await _manager.HasUncommittedChangesAsync(workspace, Ct));
    }

    [Fact]
    public async Task Push_repeated_after_its_answer_was_lost_reports_the_same_change()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");
        var pushed = await _manager.PushAsync(workspace, Ct);
        // The remote took the branch, but the worker never heard of it.
        TempGitRepository.Run(workspace.Path, "update-ref", "-d", "refs/remotes/origin/agent/t1");

        Assert.Equal(pushed, await _manager.PushAsync(workspace, Ct));
    }

    [Theory]
    [InlineData("ssh: connect to host localhost port 2222: Connection refused\nfatal: Could not read from remote repository.", true)]
    [InlineData("kex_exchange_identification: Connection closed by remote host\nfatal: Could not read from remote repository.", true)]
    [InlineData("Connection to localhost closed by remote host.\nfatal: the remote end hung up unexpectedly", true)]
    [InlineData("Timeout, server localhost not responding.", true)]
    [InlineData("ssh: Could not resolve hostname forge: Name or service not known", true)]
    [InlineData("fatal: unable to access 'http://forge/a.git/': Failed to connect to forge port 80: Connection refused", true)]
    [InlineData("git@localhost: Permission denied (publickey).\nfatal: Could not read from remote repository.", false)]
    [InlineData("Forgejo: Cannot find repository: a/b\nfatal: Could not read from remote repository.", false)]
    [InlineData("remote: hook: connection refused\n ! [remote rejected] HEAD -> agent/t1 (pre-receive hook declined)", false)]
    [InlineData(" ! [rejected] HEAD -> agent/t1 (stale info)", false)]
    public void Lost_connection_is_told_from_a_refusal(string gitError, bool unreachable) =>
        Assert.Equal(unreachable, RemoteUnreachableException.Explains(gitError));

    [Fact]
    public async Task Branch_the_master_named_is_the_one_worked_on_pushed_and_released()
    {
        var repository = _remote.AsTaskRepository() with { Branch = "feature/42-retry" };
        var workspace = await _manager.PrepareAsync(repository, "t1", Ct);
        Commit(workspace, "new.txt");

        var change = await _manager.PushAsync(workspace, Ct);
        await _manager.ReleaseAsync([repository], "t1", Ct);

        Assert.Equal("feature/42-retry", workspace.Branch);
        Assert.Equal("feature/42-retry", change!.Branch);
        Assert.Equal(change.CommitSha, _remote.Git("rev-parse", "feature/42-retry"));
        var cache = Path.Combine(_remote.WorkspaceRoot, "cache", "app.git");
        Assert.Empty(TempGitRepository.Run(cache, "branch", "--list", "feature/42-retry").Trim());
    }

    [Fact]
    public async Task Branch_without_new_commits_is_not_pushed()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);

        Assert.Null(await _manager.PushAsync(workspace, Ct));
        Assert.Empty(_remote.Git("branch", "--list", "agent/t1"));
    }

    [Fact]
    public async Task Another_worker_continues_from_the_pushed_task_branch()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");
        await _manager.PushAsync(workspace, Ct);

        var other = Manager(Path.Combine(_remote.Root, "other-worker"));
        var continued = await other.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);

        Assert.True(File.Exists(Path.Combine(continued.Path, "new.txt")));
    }

    [Fact]
    public async Task Rewritten_task_branch_replaces_the_one_this_worker_pushed()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");
        await _manager.PushAsync(workspace, Ct);
        Commit(workspace, "more.txt");
        await _manager.PushAsync(workspace, Ct);

        TempGitRepository.Run(workspace.Path, "-c", "user.name=Agent", "-c", "user.email=agent@localhost", "commit", "--quiet", "--amend", "-m", "feat: reworded");
        var change = await _manager.PushAsync(workspace, Ct);

        Assert.Equal(TempGitRepository.Run(workspace.Path, "rev-parse", "HEAD").Trim(), change!.CommitSha);
        Assert.Equal(change.CommitSha, _remote.Git("rev-parse", "agent/t1"));
    }

    [Fact]
    public async Task Task_branch_someone_else_moved_is_not_overwritten()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");
        await _manager.PushAsync(workspace, Ct);
        var other = await Manager(Path.Combine(_remote.Root, "other-worker")).PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(other, "theirs.txt");
        var theirs = TempGitRepository.Run(other.Path, "rev-parse", "HEAD").Trim();
        TempGitRepository.Run(other.Path, "push", "--quiet", "origin", "HEAD:refs/heads/agent/t1");

        TempGitRepository.Run(workspace.Path, "-c", "user.name=Agent", "-c", "user.email=agent@localhost", "commit", "--quiet", "--amend", "-m", "feat: reworded");

        await Assert.ThrowsAnyAsync<Exception>(() => _manager.PushAsync(workspace, Ct));
        Assert.Equal(theirs, _remote.Git("rev-parse", "agent/t1"));
    }

    [Fact]
    public async Task Password_is_there_for_the_command_and_its_site_only_and_stays_nowhere()
    {
        var signIns = new FakeSignIns(new GitSignIn("https://forge.example", "bot", "very-secret"));
        var manager = Manager(_remote.WorkspaceRoot, signIns);
        var workspace = await manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");

        // What git runs as it pushes sees what git itself does; the settings of its command line are in the last of these.
        var cache = Path.Combine(_remote.WorkspaceRoot, "cache", "app.git");
        var hook = Path.Combine(cache, "hooks", "pre-push");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        var seen = _remote.Root.Replace('\\', '/');
        await File.WriteAllTextAsync(
            hook,
            $"""
            #!/bin/sh
            printf 'protocol=https\nhost=forge.example\n\n' | git credential fill > '{seen}/own'
            printf 'protocol=https\nhost=other.example\n\n' | git credential fill > '{seen}/other' 2>&1
            printf '%s' "$GIT_CONFIG_PARAMETERS" > '{seen}/settings'
            """.ReplaceLineEndings("\n") + "\n",
            Ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.NotNull(await manager.PushAsync(workspace, Ct));

        var own = await File.ReadAllTextAsync(Path.Combine(_remote.Root, "own"), Ct);
        Assert.Contains("username=bot\npassword=very-secret\n", own.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", await File.ReadAllTextAsync(Path.Combine(_remote.Root, "other"), Ct), StringComparison.Ordinal);
        var settings = await File.ReadAllTextAsync(Path.Combine(_remote.Root, "settings"), Ct);
        Assert.Contains("credential", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", settings + await File.ReadAllTextAsync(Path.Combine(cache, "config"), Ct), StringComparison.Ordinal);

        // Once as the run begins and once as it ends.
        Assert.Equal(Enumerable.Repeat(("t1", "app", _remote.RepositoryPath), 2), signIns.Asked);
    }

    [Fact]
    public async Task Release_removes_the_working_copy_but_keeps_the_pushed_branch()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Commit(workspace, "new.txt");
        await _manager.PushAsync(workspace, Ct);

        await _manager.ReleaseAsync([_remote.AsTaskRepository()], "t1", Ct);

        Assert.False(Directory.Exists(workspace.Path));
        Assert.NotEmpty(_remote.Git("branch", "--list", "agent/t1"));
        var again = await _manager.PrepareAsync(_remote.AsTaskRepository(), "t1", Ct);
        Assert.True(File.Exists(Path.Combine(again.Path, "new.txt")));
    }

    [Fact]
    public async Task Commits_in_the_working_copy_are_by_the_given_author_on_this_worker()
    {
        var workspace = await _manager.PrepareAsync(_remote.AsTaskRepository() with { Author = new CommitAuthor("Swarm Bot", "bot@forge") }, "t1", Ct);
        Assert.Equal("Swarm Bot [w1] <bot@forge>", AuthorOfNewCommit(workspace));

        var other = await _manager.PrepareAsync(_remote.AsTaskRepository() with { Branch = "agent/t2" }, "t2", Ct);
        Assert.Equal("AgentSwarm [w1] <agentswarm@localhost>", AuthorOfNewCommit(other));
    }

    public void Dispose() => _remote.Dispose();

    private static GitWorkspaceManager Manager(string workspaceRoot, IGitSignIns? signIns = null) =>
        new(Options.Create(new WorkerOptions
        {
            Id = "w1",
            WorkspaceRoot = workspaceRoot,
            Repositories = { ["app"] = new RepositoryAccess() },
        }), signIns ?? new FakeSignIns());

    private static string AuthorOfNewCommit(Workspace workspace)
    {
        File.WriteAllText(Path.Combine(workspace.Path, "authored.txt"), "agent output");
        TempGitRepository.Run(workspace.Path, "add", "--all");
        TempGitRepository.Run(workspace.Path, "commit", "--quiet", "-m", "feat: authored");
        return TempGitRepository.Run(workspace.Path, "log", "-1", "--format=%an <%ae>").Trim();
    }

    private static void Commit(Workspace workspace, string fileName)
    {
        File.WriteAllText(Path.Combine(workspace.Path, fileName), "agent output");
        TempGitRepository.Run(workspace.Path, "add", "--all");
        TempGitRepository.Run(workspace.Path, "-c", "user.name=Agent", "-c", "user.email=agent@localhost", "commit", "--quiet", "-m", $"feat: add {fileName}");
    }
}
