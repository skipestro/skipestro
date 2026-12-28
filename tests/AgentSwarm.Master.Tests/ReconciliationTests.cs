using AgentSwarm.Contracts;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Usage;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class ReconciliationTests : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private WorkerRegistry _registry = null!;
    private WorkerReconciler _reconciler = null!;
    private Scheduler _scheduler = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var outbox = new Outbox("master", TimeProvider.System);
        var options = Options.Create(new MasterOptions
        {
            Repositories = { ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git", BaseBranch = "main" } },
        });
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _registry = new WorkerRegistry(_db.Database, options, TimeProvider.System);
        _reconciler = new WorkerReconciler(_db.Database, outbox, TimeProvider.System, NullLogger<WorkerReconciler>.Instance);
        _scheduler = new Scheduler(_db.Database, outbox, new FakeForges([]), new FakeCatalog(options.Value), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(outbox, new UsagePricing(options), TimeProvider.System, NullLogger<WorkerEventApplier>.Instance);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Tasks_the_worker_and_the_master_agree_on_are_left_alone()
    {
        var running = await TaskAsync(SwarmTaskStatus.Running, assignment: 3);
        var review = await TaskAsync(SwarmTaskStatus.InReview, assignment: 1);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(running, 3), new HeldAssignment(review, 1)], Ct);

        Assert.Equal(SwarmTaskStatus.Running, await StatusAsync(running));
        Assert.Equal(SwarmTaskStatus.InReview, await StatusAsync(review));
        Assert.Empty(await CommandsAsync());
        Assert.Empty(await ReconciledAsync(running));
    }

    [Fact]
    public async Task Task_whose_assignment_the_worker_has_not_read_yet_is_not_a_mismatch()
    {
        var fresh = await TaskAsync(SwarmTaskStatus.Assigned, started: false);

        await _reconciler.ReconcileAsync("w1", [], Ct);

        Assert.Equal(SwarmTaskStatus.Assigned, await StatusAsync(fresh));
        Assert.Empty(await CommandsAsync());
        Assert.Empty(await ReconciledAsync(fresh));
    }

    [Fact]
    public async Task Task_assigned_again_while_the_worker_holds_the_older_assignment_waits_for_the_command()
    {
        var fresh = await TaskAsync(SwarmTaskStatus.Assigned, assignment: 2, started: false);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(fresh, 1)], Ct);

        Assert.Equal(SwarmTaskStatus.Assigned, await StatusAsync(fresh));
        Assert.Empty(await CommandsAsync());
    }

    [Theory]
    [InlineData(SwarmTaskStatus.Assigned)]
    [InlineData(SwarmTaskStatus.Running)]
    [InlineData(SwarmTaskStatus.Stopped)]
    public async Task Task_the_worker_does_not_know_goes_back_to_the_queue(string status)
    {
        var task = await TaskAsync(status, assignment: 1);

        await _reconciler.ReconcileAsync("w1", [], Ct);

        var view = (await _tasks.GetAsync(task, Ct))!;
        Assert.Equal(SwarmTaskStatus.Queued, view.Status);
        Assert.Null(view.WorkerId);
        Assert.Empty(await CommandsAsync());
        Assert.Contains("does not know", Assert.Single(await ReconciledAsync(task)).Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Task_in_review_the_worker_does_not_know_stays_in_review_without_a_worker()
    {
        var task = await TaskAsync(SwarmTaskStatus.InReview);

        await _reconciler.ReconcileAsync("w1", [], Ct);

        var view = (await _tasks.GetAsync(task, Ct))!;
        Assert.Equal(SwarmTaskStatus.InReview, view.Status);
        Assert.Null(view.WorkerId);
        Assert.Empty(await CommandsAsync());
        Assert.Single(await ReconciledAsync(task));
    }

    [Fact]
    public async Task Task_of_another_worker_is_not_touched_by_a_registration()
    {
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);
        var task = await TaskAsync(SwarmTaskStatus.Running, workerId: "w2");

        await _reconciler.ReconcileAsync("w1", [], Ct);

        Assert.Equal(SwarmTaskStatus.Running, await StatusAsync(task));
    }

    [Fact]
    public async Task Task_the_master_re_planned_is_stopped_and_dropped_on_the_worker()
    {
        var task = await TaskAsync(SwarmTaskStatus.Queued, workerId: null);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(task, 4)], Ct);

        await AssertStoppedAndDroppedAsync(task, 4);
        Assert.Equal(SwarmTaskStatus.Queued, await StatusAsync(task));
    }

    [Theory]
    [InlineData(SwarmTaskStatus.Cancelled)]
    [InlineData(SwarmTaskStatus.Failed)]
    [InlineData(SwarmTaskStatus.Done)]
    public async Task Task_that_ended_is_stopped_and_dropped_on_the_worker(string status)
    {
        var task = await TaskAsync(status);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(task, 1)], Ct);

        var commands = await CommandsAsync();
        Assert.Equal(new ReleaseTask(task, 1), Assert.Single(commands).PayloadAs<ReleaseTask>());
        Assert.Single(await ReconciledAsync(task));
    }

    [Fact]
    public async Task Task_assigned_to_another_worker_is_stopped_and_dropped_on_this_one()
    {
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);
        var task = await TaskAsync(SwarmTaskStatus.Running, workerId: "w2", assignment: 2);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(task, 1)], Ct);

        await AssertStoppedAndDroppedAsync(task, 1);
        Assert.Equal("w2", (await _tasks.GetAsync(task, Ct))!.WorkerId);
    }

    [Fact]
    public async Task Task_the_master_assigned_with_another_number_is_stopped_and_dropped_on_the_worker()
    {
        var task = await TaskAsync(SwarmTaskStatus.Running, assignment: 3);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(task, 2)], Ct);

        await AssertStoppedAndDroppedAsync(task, 2);
        Assert.Equal(SwarmTaskStatus.Running, await StatusAsync(task));
    }

    [Fact]
    public async Task Task_the_master_does_not_know_is_stopped_and_dropped_on_the_worker()
    {
        await _reconciler.ReconcileAsync("w1", [new HeldAssignment("no-such-task", 1)], Ct);

        var commands = await CommandsAsync();
        Assert.Equal([MessageTypes.CancelTask, MessageTypes.ReleaseTask], commands.Select(c => c.Type));
        Assert.All(commands, c => Assert.Equal("no-such-task", c.CorrelationId));
    }

    [Fact]
    public async Task Task_its_forge_ended_while_it_was_stopping_ends_as_decided_instead_of_being_queued_again()
    {
        var task = await TaskAsync(SwarmTaskStatus.Stopped);
        await ExecuteAsync("UPDATE tasks SET end_status = @end, end_reason = 'The pull request was merged.' WHERE id = @id", new { end = SwarmTaskStatus.Done, id = task });

        await _reconciler.ReconcileAsync("w1", [], Ct);

        Assert.Equal(SwarmTaskStatus.Done, await StatusAsync(task));
        Assert.Empty(await CommandsAsync());
        Assert.Contains((await _tasks.GetEventsAsync(task, Ct)).Select(e => e.Kind), k => k == TaskEvents.Done);
    }

    [Fact]
    public async Task Removed_worker_that_registers_again_is_told_to_drop_every_working_copy_it_kept()
    {
        var task = await TaskAsync(SwarmTaskStatus.Running, assignment: 1);
        Assert.True(await _registry.RemoveAsync("w1", Ct));
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);

        await _reconciler.ReconcileAsync("w1", [new HeldAssignment(task, 1)], Ct);

        await AssertStoppedAndDroppedAsync(task, 1);
        Assert.Equal(SwarmTaskStatus.Queued, await StatusAsync(task));
    }

    [Fact]
    public async Task Each_assignment_of_a_task_carries_a_higher_number()
    {
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ExecuteAsync("UPDATE tasks SET status = 'Queued' WHERE id = @id", new { id = task.Id });
        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.TakeAwayAsync(task.Id);
        }

        await _scheduler.AssignQueuedAsync(Ct);

        var assigns = (await CommandsAsync()).Where(c => c.Type == MessageTypes.AssignTask).Select(c => c.PayloadAs<AssignTask>().Assignment);
        Assert.Equal([1, 2], assigns);
    }

    [Fact]
    public async Task Events_of_an_older_assignment_are_ignored_even_from_the_same_worker()
    {
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ExecuteAsync("UPDATE tasks SET status = 'Queued' WHERE id = @id", new { id = task.Id });
        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.TakeAwayAsync(task.Id);
        }

        await _scheduler.AssignQueuedAsync(Ct);

        await ApplyAsync(task.Id, 1, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started, Assignment: 1));
        await ApplyAsync(task.Id, 2, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Failed, Error: "Old run.", Assignment: 1));

        Assert.Equal(SwarmTaskStatus.Assigned, await StatusAsync(task.Id));
        Assert.Equal(["Assigned", "Assigned"], (await _tasks.GetEventsAsync(task.Id, Ct)).Select(e => e.Kind));

        await ApplyAsync(task.Id, 3, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started, Assignment: 2));

        Assert.Equal(SwarmTaskStatus.Running, await StatusAsync(task.Id));
    }

    private async Task AssertStoppedAndDroppedAsync(string taskId, int assignment)
    {
        var commands = await CommandsAsync();
        Assert.Equal([MessageTypes.CancelTask, MessageTypes.ReleaseTask], commands.Select(c => c.Type));
        Assert.All(commands, c => Assert.Equal(taskId, c.CorrelationId));
        Assert.Equal(new CancelTask(taskId, assignment), commands[0].PayloadAs<CancelTask>());
        Assert.Equal(new ReleaseTask(taskId, assignment), commands[1].PayloadAs<ReleaseTask>());
        Assert.Contains($"holds assignment {assignment}", Assert.Single(await ReconciledAsync(taskId)).Summary, StringComparison.Ordinal);
    }

    /// <summary>A task in the given state, as if the scheduler had assigned it and the worker had reported on it.</summary>
    private async Task<string> TaskAsync(string status, string? workerId = "w1", int assignment = 1, bool started = true)
    {
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        await ExecuteAsync("UPDATE tasks SET status = @status, assignment = @assignment WHERE id = @id", new { status, assignment, id = task.Id });
        if (workerId is not null)
        {
            await using (var connection = await _db.Database.OpenAsync(Ct))
            {
                await connection.GiveAsync(task.Id, workerId, assignment);
            }

            await ExecuteAsync("INSERT INTO task_events (task_id, message_id, kind, occurred_at) VALUES (@id, 'a-' || @id, 'Assigned', '2026-01-01T00:00:00Z')", new { id = task.Id });
            if (started)
            {
                await ExecuteAsync("INSERT INTO task_events (task_id, message_id, kind, occurred_at) VALUES (@id, 's-' || @id, 'Started', '2026-01-01T00:00:01Z')", new { id = task.Id });
            }
        }

        return task.Id;
    }

    private async Task<string> StatusAsync(string taskId) => (await _tasks.GetAsync(taskId, Ct))!.Status;

    private async Task<IEnumerable<TaskEventView>> ReconciledAsync(string taskId) =>
        (await _tasks.GetEventsAsync(taskId, Ct)).Where(e => e.Kind == TaskEvents.Reconciled);

    private async Task ExecuteAsync(string sql, object parameters)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync(sql, parameters);
    }

    private async Task<List<Envelope>> CommandsAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var rows = await connection.QueryAsync<byte[]>("SELECT body FROM outbox WHERE subject LIKE 'swarm.worker.%.cmd' ORDER BY rowid");
        return rows.Select(body => ProtocolJson.Deserialize<Envelope>(body)).ToList();
    }

    private Task<InboxDecision> ApplyAsync<T>(string taskId, long seq, string type, T payload) =>
        _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), "w1", taskId, seq, type, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(payload)),
            _events.HandleAsync,
            Ct);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
