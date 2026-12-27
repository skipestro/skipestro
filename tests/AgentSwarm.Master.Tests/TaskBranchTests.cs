using AgentSwarm.Contracts;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

/// <summary>How a task's branches are named when it is created, and what the worker is told.</summary>
public sealed class TaskBranchTests : IAsyncLifetime
{
    private readonly MasterOptions _options = new()
    {
        BranchTemplate = "agent/{issue}-{slug}",
        Repositories =
        {
            ["app"] = new CatalogRepository { Url = "ssh://forge/app.git", BranchTemplate = "feature/{shortId}-{slug}" },
            ["lib"] = new CatalogRepository { Url = "ssh://forge/lib.git" },
        },
    };

    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private TaskCreation _creation = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(_options);
        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System, options, new FakeCatalog(options.Value));
        _creation = new TaskCreation(_tasks, new FakeCatalog(options.Value));
        _scheduler = new Scheduler(_db.Database, outbox, new FakeForges([]), new FakeCatalog(options.Value), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _registry = new WorkerRegistry(_db.Database, options, TimeProvider.System);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app", "lib"], [WorkerComponent.Agent("claude")]), Ct);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Branch_is_named_by_the_repositorys_template_and_sent_to_the_worker()
    {
        var task = await CreateAsync(new CreateTaskRequest("app", "Retry the push", ""));

        var branch = $"feature/{task.Id[..8]}-retry-the-push";
        Assert.Equal(branch, Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct)).Branch);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(branch, Assert.Single((await AssignedAsync()).Repositories).Branch);
    }

    [Fact]
    public async Task Branch_the_template_cannot_name_is_named_after_the_title_and_id_and_the_log_says_why()
    {
        var task = await CreateAsync(new CreateTaskRequest("lib", "Retry the push", ""));

        var branch = $"agent/retry-the-push-{task.Id[..8]}";
        Assert.Equal(branch, Assert.Single(await _tasks.GetRepositoriesAsync(task.Id, Ct)).Branch);
        var note = Assert.Single(await _tasks.GetEventsAsync(task.Id, Ct), e => e.Kind == TaskEvents.BranchUnnamed);
        Assert.Equal(
            $"Branch for 'lib' named '{branch}', not from the template: the template 'agent/{{issue}}-{{slug}}' needs {{issue}}, and the task has no issue",
            note.Summary);
    }

    [Fact]
    public async Task Draft_is_queued_also_if_the_template_cannot_name_its_branch()
    {
        using var drafts = new TaskDrafts(_db.Database, new FakeForges([]), new FakeCatalog(_options), Options.Create(_options), TimeProvider.System);
        var draft = await CreateAsync(new CreateTaskRequest("lib", "Retry the push", "", Draft: true));

        Assert.Equal(ControlOutcome.Done, (await drafts.QueueAsync(draft.Id, null, Ct)).Outcome);
        Assert.Equal($"agent/retry-the-push-{draft.Id[..8]}", Assert.Single(await _tasks.GetRepositoriesAsync(draft.Id, Ct)).Branch);
    }

    [Fact]
    public async Task Given_branch_name_is_used_and_refused_once_another_task_has_it()
    {
        var first = await CreateAsync(new CreateTaskRequest("lib", "One", "", Branches: new Dictionary<string, string> { ["lib"] = " fix/push " }));

        Assert.Equal("fix/push", Assert.Single(await _tasks.GetRepositoriesAsync(first.Id, Ct)).Branch);
        var taken = await _creation.CreateAsync(new CreateTaskRequest("lib", "Two", "", Branches: new Dictionary<string, string> { ["lib"] = "Fix/Push" }), Ct);
        Assert.Null(taken.Task);
        Assert.Contains("already the branch of another task in 'lib'", Assert.Single(taken.Errors["branches"]), StringComparison.Ordinal);
        Assert.Single(await _tasks.ListAsync(Ct));
    }

    [Fact]
    public async Task Given_branch_name_git_refuses_is_refused()
    {
        var result = await _creation.CreateAsync(new CreateTaskRequest("lib", "One", "", Branches: new Dictionary<string, string> { ["lib"] = "fix push" }), Ct);

        Assert.Null(result.Task);
        Assert.Equal("Branch for 'lib': 'fix push' is not a valid branch name: it contains a space.", Assert.Single(result.Errors["repository"]));
    }

    [Fact]
    public async Task Branch_the_template_names_like_another_tasks_gets_a_name_of_its_own()
    {
        _options.Repositories["app"].BranchTemplate = "fix/{slug}";
        await CreateAsync(new CreateTaskRequest("app", "Retry the push", ""));

        var second = await CreateAsync(new CreateTaskRequest("app", "Retry the PUSH", ""));

        Assert.Equal($"agent/retry-the-push-{second.Id[..8]}", Assert.Single(await _tasks.GetRepositoriesAsync(second.Id, Ct)).Branch);
    }

    private async Task<TaskView> CreateAsync(CreateTaskRequest request)
    {
        var result = await _creation.CreateAsync(request, Ct);
        Assert.Empty(result.Errors);
        return result.Task!;
    }

    private async Task<AssignTask> AssignedAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var body = await connection.ExecuteScalarAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid LIMIT 1");
        return ProtocolJson.Deserialize<Envelope>(body!).PayloadAs<AssignTask>();
    }
}
