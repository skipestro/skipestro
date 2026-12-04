using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker.Workspaces;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class GitWorkspaceManagerTests : IDisposable
{
    private readonly TempGitRepository _repo = new();
    private readonly GitWorkspaceManager _manager;

    public GitWorkspaceManagerTests()
    {
        _manager = new GitWorkspaceManager(Options.Create(new WorkerOptions
        {
            WorkspaceRoot = _repo.WorkspaceRoot,
            Repositories = { ["app"] = _repo.RepositoryPath },
        }));
    }

    [Fact]
    public async Task Workspace_is_a_worktree_on_the_task_branch()
    {
        var workspace = await _manager.PrepareAsync("app", "t1", TestContext.Current.CancellationToken);

        Assert.Equal("agent/t1", workspace.Branch);
        Assert.True(File.Exists(Path.Combine(workspace.Path, "README.md")));
        Assert.Contains("agent/t1", _repo.Git("branch", "--list", "agent/t1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preparing_again_reuses_the_workspace_and_keeps_its_changes()
    {
        var first = await _manager.PrepareAsync("app", "t1", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(first.Path, "work.txt"), "in progress", TestContext.Current.CancellationToken);

        var second = await _manager.PrepareAsync("app", "t1", TestContext.Current.CancellationToken);

        Assert.Equal(first, second);
        Assert.True(File.Exists(Path.Combine(second.Path, "work.txt")));
    }

    [Fact]
    public async Task Uncommitted_changes_are_committed_to_the_task_branch()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = await _manager.PrepareAsync("app", "t1", ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "new.txt"), "agent output", ct);

        var head = await _manager.CommitAllAsync(workspace, "agent: add new.txt", ct);

        Assert.Equal(head, _repo.Git("rev-parse", "agent/t1"));
        Assert.Equal("agent: add new.txt", _repo.Git("log", "-1", "--format=%s", "agent/t1"));
        Assert.Equal("new.txt", _repo.Git("diff", "--name-only", "HEAD", "agent/t1"));
    }

    [Fact]
    public async Task Clean_workspace_needs_no_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = await _manager.PrepareAsync("app", "t1", ct);

        var head = await _manager.CommitAllAsync(workspace, "nothing", ct);

        Assert.Equal(_repo.Git("rev-parse", "HEAD"), head);
    }

    [Fact]
    public async Task Unknown_repository_is_refused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.PrepareAsync("missing", "t1", TestContext.Current.CancellationToken));
    }

    public void Dispose() => _repo.Dispose();
}
