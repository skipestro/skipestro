using AgentSwarm.Contracts;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class MasterTests : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;
    private MasterOptions _options = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _registry = new WorkerRegistry(_db.Database, TimeProvider.System);
        var options = Options.Create(_options = new MasterOptions
        {
            Repositories =
            {
                ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git", BaseBranch = "main" },
                ["docs"] = new CatalogRepository { Url = "ssh://git@forge/docs.git" },
            },
        });
        _scheduler = new Scheduler(_db.Database, outbox, new FakeForges([]), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(outbox, TimeProvider.System, NullLogger<WorkerEventApplier>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Worker_with_another_protocol_version_is_refused()
    {
        var reply = await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version + 1, 1, ["app"], AgentAuth.ApiKey), Ct);

        Assert.False(reply.Accepted);
        Assert.Contains("not supported", reply.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Queued_task_goes_to_a_worker_with_its_repository_and_a_free_slot()
    {
        await _registry.RegisterAsync(new RegisterRequest("other", Protocol.Version, 1, ["docs"], AgentAuth.ApiKey), Ct);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["app"], AgentAuth.ApiKey), Ct);
        var first = await _tasks.CreateAsync("app", "First", "", Ct);
        var second = await _tasks.CreateAsync("app", "Second", "", Ct);

        var assigned = await _scheduler.AssignQueuedAsync(Ct);

        Assert.Equal(1, assigned);
        Assert.Equal(SwarmTaskStatus.Assigned, (await _tasks.GetAsync(first.Id, Ct))!.Status);
        Assert.Equal("w1", (await _tasks.GetAsync(first.Id, Ct))!.WorkerId);
        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(second.Id, Ct))!.Status);

        var command = Assert.Single(await OutboxAsync());
        Assert.Equal(MessageTypes.AssignTask, command.Envelope.Type);
        Assert.Equal(Subjects.WorkerCommands("w1"), command.Subject);
        var assign = command.Envelope.PayloadAs<AssignTask>();
        Assert.Equal(first.Id, assign.TaskId);
        Assert.Equal([new TaskRepository("app", "ssh://git@forge/app.git", "main")], assign.Repositories);
    }

    [Fact]
    public async Task Task_on_a_repository_missing_from_the_catalog_stays_queued()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["gone"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("gone", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Task_without_a_capable_worker_stays_queued()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["docs"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Worker_that_cannot_sign_in_to_claude_gets_no_tasks_until_it_registers_with_credentials()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["app"], AgentAuth.None), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(AgentAuth.None, Assert.Single(await _registry.ListAsync(Ct)).AgentAuth);

        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["app"], AgentAuth.SubscriptionToken), Ct);

        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal("w1", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
        Assert.Equal(AgentAuth.SubscriptionToken, Assert.Single(await _registry.ListAsync(Ct)).AgentAuth);
    }

    [Fact]
    public async Task Task_runs_on_its_own_model_else_on_the_default()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 2, ["app"], AgentAuth.ApiKey), Ct);
        var own = await _tasks.CreateAsync("app", "Own", "", Ct, model: "opus");
        var plain = await _tasks.CreateAsync("app", "Plain", "", Ct);
        _options.DefaultModel = "haiku";

        await _scheduler.AssignQueuedAsync(Ct);

        var models = (await OutboxAsync()).Select(c => c.Envelope.PayloadAs<AssignTask>()).ToDictionary(a => a.TaskId, a => a.Model);
        Assert.Equal("opus", models[own.Id]);
        Assert.Equal("haiku", models[plain.Id]);
        Assert.Null((await _tasks.GetAsync(plain.Id, Ct))!.Model);
    }

    [Fact]
    public async Task Worker_events_drive_the_task_to_review()
    {
        var task = await AssignedTaskAsync();

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started));
        await ApplyAsync("w1", task.Id, 2, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.SessionStarted, SessionId: "s-1"));
        Assert.Equal(SwarmTaskStatus.Running, (await _tasks.GetAsync(task.Id, Ct))!.Status);

        await ApplyAsync(
            "w1",
            task.Id,
            3,
            MessageTypes.TaskResult,
            new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")], "s-1", 4, 0.75m, 100, 50));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.InReview, view.Status);
        Assert.Equal([new TaskChangeView("app", "agent/x", "abc123")], await _tasks.GetChangesAsync(task.Id, Ct));
        Assert.Equal("s-1", view.SessionId);
        Assert.Equal(0.75m, view.CostUsd);
        Assert.Equal(3, (await _tasks.GetEventsAsync(task.Id, Ct)).Count);
    }

    [Fact]
    public async Task Counters_add_up_over_the_runs_of_a_task()
    {
        var task = await AssignedTaskAsync();
        var change = new RepositoryChange("app", "agent/x", "abc123");

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [change], "s-1", 4, 0.75m, 100, 50));
        await ApplyAsync("w1", task.Id, 2, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [change with { CommitSha = "def456" }], "s-1", 2, 0.5m, 10, 5));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(6, view.Turns);
        Assert.Equal(1.25m, view.CostUsd);
        Assert.Equal(110, view.InputTokens);
        Assert.Equal("def456", Assert.Single(await _tasks.GetChangesAsync(task.Id, Ct)).CommitSha);
    }

    [Fact]
    public async Task Success_without_changes_counts_as_a_failure()
    {
        var task = await AssignedTaskAsync();

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, []));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Failed, view.Status);
        Assert.Contains("without changing", view.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_result_keeps_the_error()
    {
        var task = await AssignedTaskAsync();

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Failed, Error: "boom"));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Failed, view.Status);
        Assert.Equal("boom", view.Error);
    }

    [Theory]
    [InlineData(TaskOutcome.Failed)]
    [InlineData(TaskOutcome.Cancelled)]
    public async Task Task_that_ends_without_review_has_its_working_copy_released(TaskOutcome outcome)
    {
        var task = await AssignedTaskAsync();

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, outcome, Error: "boom"));

        var release = (await OutboxAsync()).Single(c => c.Envelope.Type == MessageTypes.ReleaseTask);
        Assert.Equal(Subjects.WorkerCommands("w1"), release.Subject);
        Assert.Equal(task.Id, release.Envelope.PayloadAs<ReleaseTask>().TaskId);
    }

    [Fact]
    public async Task Task_in_review_keeps_its_working_copy()
    {
        var task = await AssignedTaskAsync();

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")]));

        Assert.DoesNotContain(await OutboxAsync(), c => c.Envelope.Type == MessageTypes.ReleaseTask);
    }

    [Fact]
    public async Task Events_from_a_worker_that_does_not_own_the_task_are_ignored()
    {
        var task = await AssignedTaskAsync();
        await _registry.RegisterAsync(new RegisterRequest("intruder", Protocol.Version, 1, ["app"], AgentAuth.ApiKey), Ct);

        await ApplyAsync("intruder", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded));

        Assert.Equal(SwarmTaskStatus.Assigned, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Empty(await _tasks.GetEventsAsync(task.Id, Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<TaskView> AssignedTaskAsync()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, 1, ["app"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        return task;
    }

    private Task<InboxDecision> ApplyAsync<T>(string sender, string taskId, long seq, string type, T payload) =>
        _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), sender, taskId, seq, type, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(payload)),
            _events.HandleAsync,
            Ct);

    private async Task<List<(string Subject, Envelope Envelope)>> OutboxAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var rows = await connection.QueryAsync<(string Subject, byte[] Body)>("SELECT subject, body FROM outbox ORDER BY rowid");
        return rows.Select(r => (r.Subject, ProtocolJson.Deserialize<Envelope>(r.Body))).ToList();
    }
}
