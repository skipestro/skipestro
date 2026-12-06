using AgentSwarm.Contracts;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Usage;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class MasterTests : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private TaskControl _control = null!;
    private TaskDeletion _deletion = null!;
    private TaskQuestions _questions = null!;
    private WorkerRegistry _registry = null!;
    private TaskAttention _attention = null!;
    private Scheduler _scheduler = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;
    private MasterOptions _options = null!;
    private readonly ManualClock _clock = new();

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _control = new TaskControl(_db.Database, outbox, TimeProvider.System);
        _deletion = new TaskDeletion(_db.Database, outbox);
        _questions = new TaskQuestions(_db.Database, outbox, TimeProvider.System);
        var options = Options.Create(_options = new MasterOptions
        {
            Repositories =
            {
                ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git", BaseBranch = "main" },
                ["docs"] = new CatalogRepository { Url = "ssh://git@forge/docs.git" },
            },
            Pricing =
            {
                ["claude-haiku"] = new ModelPrice { Input = 1m, CacheWrite = 1.25m, CacheRead = 0.1m, Output = 5m },
                ["claude-haiku-5-5"] = new ModelPrice { Input = 0.1m, CacheWrite = 0.125m, CacheRead = 0.01m, Output = 0.5m },
            },
        });
        _registry = new WorkerRegistry(_db.Database, options, _clock);
        _attention = new TaskAttention(_db.Database, options, _clock);
        _scheduler = new Scheduler(_db.Database, outbox, new FakeForges([]), options, _clock, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(outbox, new UsagePricing(options), TimeProvider.System, NullLogger<WorkerEventApplier>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Worker_with_another_protocol_version_is_refused()
    {
        var reply = await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version + 1, ["app"], AgentAuth.ApiKey), Ct);

        Assert.False(reply.Accepted);
        Assert.Contains("not supported", reply.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_list_shows_the_version_each_worker_registered_with()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey, "0.35.0+aaa"), Ct);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey, "0.36.0+bbb"), Ct);
        await _registry.RegisterAsync(new RegisterRequest("old", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);

        var workers = await _registry.ListAsync(Ct);

        Assert.Equal("0.36.0+bbb", workers.Single(w => w.Id == "w1").Version);
        Assert.Null(workers.Single(w => w.Id == "old").Version);
    }

    [Fact]
    public async Task Queued_task_goes_to_an_idle_worker_with_its_repository()
    {
        await _registry.RegisterAsync(new RegisterRequest("other", Protocol.Version, ["docs"], AgentAuth.ApiKey), Ct);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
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
        Assert.Equal([new TaskRepository("app", "ssh://git@forge/app.git", "main", Branch: $"agent/{first.Id}")], assign.Repositories);
    }

    [Fact]
    public async Task Worker_list_shows_the_task_each_worker_runs()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["docs"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("app", "First", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);

        var workers = (await _registry.ListAsync(Ct)).ToDictionary(w => w.Id);

        var current = workers["w1"].CurrentTask!;
        Assert.Equal((task.Id, "First", SwarmTaskStatus.Assigned), (current.Id, current.Title, current.Status));
        Assert.NotNull(current.TakenAt);
        Assert.Equal((TaskEvents.Assigned, "w1"), (current.LastEvent!.Kind, current.LastEvent.Summary));
        Assert.Equal(WorkerState.Starting, workers["w1"].State);
        Assert.Null(workers["w2"].CurrentTask);
        Assert.Equal(WorkerState.Idle, workers["w2"].State);
    }

    [Fact]
    public async Task Worker_list_shows_the_latest_event_of_the_running_task_and_the_tasks_a_worker_holds()
    {
        var stopped = await StoppedTaskAsync();
        var inReview = await _tasks.CreateAsync("app", "Reviewed", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync("w1", inReview.Id, 1, MessageTypes.TaskResult, new TaskResult(inReview.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/r", "abc")], "s-2"));
        var running = await _tasks.CreateAsync("app", "Running", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync("w1", running.Id, 1, MessageTypes.TaskProgress, new TaskProgress(running.Id, ProgressKind.Started));
        await ApplyAsync("w1", running.Id, 2, MessageTypes.TaskProgress, new TaskProgress(running.Id, ProgressKind.ToolUse, Summary: "Bash"));

        var worker = Assert.Single(await _registry.ListAsync(Ct));

        Assert.Equal(WorkerState.Busy, worker.State);
        Assert.Equal(running.Id, worker.CurrentTask!.Id);
        Assert.Equal((TaskEvents.ToolUse, "Bash"), (worker.CurrentTask.LastEvent!.Kind, worker.CurrentTask.LastEvent.Summary));
        Assert.Equal((1, 1), (worker.TasksInReview, worker.TasksStopped));
        Assert.NotEqual(stopped.Id, worker.CurrentTask.Id);
    }

    [Fact]
    public async Task Worker_that_cannot_sign_in_to_claude_shows_as_such_while_idle()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.None), Ct);

        Assert.Equal(WorkerState.NoClaude, Assert.Single(await _registry.ListAsync(Ct)).State);
    }

    [Fact]
    public async Task Queued_task_needs_attention_while_no_worker_able_to_sign_in_serves_its_repositories()
    {
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        Assert.Contains("no worker that can sign in to Claude has registered", Assert.Single(await _attention.ListAsync(Ct)).Reason, StringComparison.Ordinal);

        await _registry.RegisterAsync(new RegisterRequest("docs-only", Protocol.Version, ["docs"], AgentAuth.ApiKey), Ct);
        await _registry.RegisterAsync(new RegisterRequest("unsigned", Protocol.Version, ["app"], AgentAuth.None), Ct);
        var item = Assert.Single(await _attention.ListAsync(Ct));
        Assert.Equal((task.Id, SwarmTaskStatus.Queued), (item.TaskId, item.Status));
        Assert.Contains("serves app", item.Reason, StringComparison.Ordinal);

        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app", "docs"], AgentAuth.ApiKey), Ct);
        Assert.Empty(await _attention.ListAsync(Ct));
    }

    [Fact]
    public async Task Stopped_and_recently_failed_tasks_need_attention()
    {
        var stopped = await StoppedTaskAsync();
        var failed = await _tasks.CreateAsync("app", "Broken", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync("w1", failed.Id, 1, MessageTypes.TaskResult, new TaskResult(failed.Id, TaskOutcome.Failed, [], "s-2", Error: "Broke."));
        var old = await _tasks.CreateAsync("app", "Old", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync("w1", old.Id, 1, MessageTypes.TaskResult, new TaskResult(old.Id, TaskOutcome.Failed, [], "s-3", Error: "Long ago."));
        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                "UPDATE tasks SET updated_at = @at WHERE id = @id",
                new { at = (DateTimeOffset.UtcNow - TaskAttention.RecentFailures - TimeSpan.FromHours(1)).ToString("O"), id = old.Id });
        }

        var items = await _attention.ListAsync(Ct);

        Assert.Equal(
            [(stopped.Id, SwarmTaskStatus.Stopped), (failed.Id, SwarmTaskStatus.Failed)],
            items.Select(i => (i.TaskId, i.Status)));
        Assert.Equal("Broke.", items[1].Reason);
    }

    [Fact]
    public async Task Worker_is_online_while_its_heartbeats_come()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        var registered = _clock.Now;
        Assert.True(Assert.Single(await _registry.ListAsync(Ct)).Online);

        _clock.Now += _options.WorkerOfflineAfter + TimeSpan.FromSeconds(1);
        var silent = Assert.Single(await _registry.ListAsync(Ct));
        Assert.False(silent.Online);
        Assert.Equal(registered, silent.LastSeenAt);

        Assert.True(await _registry.RecordHeartbeatAsync("w1", Ct));
        var alive = Assert.Single(await _registry.ListAsync(Ct));
        Assert.True(alive.Online);
        Assert.Equal(_clock.Now, alive.LastSeenAt);
    }

    [Fact]
    public async Task Heartbeat_of_a_worker_taken_out_of_the_swarm_does_not_bring_it_back()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        await _registry.RemoveAsync("w1", Ct);

        Assert.False(await _registry.RecordHeartbeatAsync("w1", Ct));
        Assert.Empty(await _registry.ListAsync(Ct));
    }

    [Fact]
    public async Task Offline_worker_gets_no_task_until_its_heartbeats_come_again()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        _clock.Now += _options.WorkerOfflineAfter + TimeSpan.FromSeconds(1);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Contains("every worker that serves app is offline", Assert.Single(await _attention.ListAsync(Ct)).Reason, StringComparison.Ordinal);

        await _registry.RecordHeartbeatAsync("w1", Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal("w1", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
    }

    [Fact]
    public async Task Worker_offline_for_long_with_tasks_needs_attention()
    {
        var running = await RunningTaskAsync();
        await _registry.RegisterAsync(new RegisterRequest("idle", Protocol.Version, ["docs"], AgentAuth.ApiKey), Ct);
        var lastSeen = _clock.Now;

        _clock.Now += _options.WorkerLostAfter - TimeSpan.FromSeconds(1);
        Assert.Empty(await _attention.LostWorkersAsync(Ct));

        _clock.Now += TimeSpan.FromSeconds(2);
        var lost = Assert.Single(await _attention.LostWorkersAsync(Ct));
        Assert.Equal(("w1", lastSeen), (lost.WorkerId, lost.LastSeenAt));
        Assert.Equal([new HeldTask(running.Id, "Fix", SwarmTaskStatus.Running)], lost.Tasks);

        await _registry.RecordHeartbeatAsync("w1", Ct);
        Assert.Empty(await _attention.LostWorkersAsync(Ct));
    }

    [Fact]
    public async Task Task_on_a_repository_missing_from_the_catalog_stays_queued()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["gone"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("gone", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Task_without_a_capable_worker_stays_queued()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["docs"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Worker_that_cannot_sign_in_to_claude_gets_no_tasks_until_it_registers_with_credentials()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.None), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);

        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(AgentAuth.None, Assert.Single(await _registry.ListAsync(Ct)).AgentAuth);

        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.SubscriptionToken), Ct);

        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal("w1", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
        Assert.Equal(AgentAuth.SubscriptionToken, Assert.Single(await _registry.ListAsync(Ct)).AgentAuth);
    }

    [Fact]
    public async Task Task_runs_on_its_own_model_else_on_the_default()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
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
            new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")], "s-1", 4));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.InReview, view.Status);
        Assert.Equal([new TaskChangeView("app", "agent/x", "abc123")], await _tasks.GetChangesAsync(task.Id, Ct));
        Assert.Equal("s-1", view.SessionId);
        Assert.Equal(
            [("Assigned", "w1"), ("Started", null), ("SessionStarted", "s-1"), ("Result:Succeeded", null)],
            (await _tasks.GetEventsAsync(task.Id, Ct)).Select(e => (e.Kind, e.Summary)));
    }

    [Fact]
    public async Task Master_records_what_it_does_with_a_task_among_its_events()
    {
        var task = await RunningTaskAsync();
        await _control.StopAsync(task.Id, Ct);
        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled, [], "s-1"));
        await _control.ContinueAsync(task.Id, Ct);
        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Failed, [], "s-1", Error: "Broke."));
        await _tasks.RetryAsync(task.Id, Ct, " Try the other way. ");

        Assert.Equal(
            [
                ("Assigned", "w1"),
                ("Started", null),
                ("SessionStarted", "s-1"),
                ("Stopped", null),
                ("Result:Cancelled", null),
                ("Continued", "In its session on w1."),
                ("Result:Failed", "Broke."),
                ("Retried", "Try the other way."),
            ],
            (await _tasks.GetEventsAsync(task.Id, Ct)).Select(e => (e.Kind, e.Summary)));
    }

    [Fact]
    public async Task Turns_add_up_over_the_runs_of_a_task()
    {
        var task = await AssignedTaskAsync();
        var change = new RepositoryChange("app", "agent/x", "abc123");

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [change], "s-1", 4));
        await ApplyAsync("w1", task.Id, 2, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [change with { CommitSha = "def456" }], "s-1", 2));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(6, view.Turns);
        Assert.Equal("def456", Assert.Single(await _tasks.GetChangesAsync(task.Id, Ct)).CommitSha);
    }

    [Fact]
    public async Task Tokens_of_each_model_response_count_as_they_come_with_their_cost()
    {
        var task = await AssignedTaskAsync();
        Assert.Null((await _tasks.GetAsync(task.Id, Ct))!.CostUsd);

        // One response reported twice, the second time with its full output; priced by its exact id.
        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskUsage, new TaskUsage(task.Id, "m1", "claude-haiku-5-5", 1000, 100, 10_000, 200));
        await ApplyAsync("w1", task.Id, 2, MessageTypes.TaskUsage, new TaskUsage(task.Id, "m1", "claude-haiku-5-5", 1000, 100, 10_000, 2000));
        // A dated id finds its family's price; a model without one counts its tokens but no cost.
        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskUsage, new TaskUsage(task.Id, "m2", "claude-haiku-4-5-20251001", 1000, 0, 0, 1000));
        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskUsage, new TaskUsage(task.Id, "m3", "unknown-model", 1, 0, 0, 1));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(1000 + 100 + 10_000 + 1000 + 1, view.InputTokens);
        Assert.Equal(2000 + 1000 + 1, view.OutputTokens);
        // m1: 1000 × 0.1 + 100 × 0.125 + 10000 × 0.01 + 2000 × 0.5 = 1212.5 → 1213 µ$; m2: 1000 × 1 + 1000 × 5.
        Assert.Equal(0.007213m, view.CostUsd);
        var responses = await _tasks.GetUsageAsync(task.Id, Ct);
        Assert.Equal([2000L, 1000L, 1L], responses.Select(r => r.Usage.Output));
        Assert.Equal([1213L, 6000L, null], responses.Select(r => r.Usage.CostMicroUsd));
        Assert.Equal(SwarmTaskStatus.Assigned, view.Status);
        Assert.Equal(["Assigned"], (await _tasks.GetEventsAsync(task.Id, Ct)).Select(e => e.Kind));
    }

    [Fact]
    public async Task Tokens_count_even_from_a_worker_the_task_has_left()
    {
        var task = await AssignedTaskAsync();
        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync("UPDATE tasks SET worker_id = NULL, status = 'Queued' WHERE id = @id", new { id = task.Id });
        }

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskUsage, new TaskUsage(task.Id, "m1", "claude-haiku-5-5", 10, 0, 0, 10));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal((10L, 10L), (view.InputTokens, view.OutputTokens));
    }

    [Fact]
    public async Task Totals_of_tasks_before_usage_by_message_are_kept()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations.Where(m => m.Version < 21)]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, title, description, status, cost_usd, input_tokens, output_tokens, created_at, updated_at)
                VALUES ('old', 'app', 'Fix', '', 'Done', '1.234567', 100, 50, '2026-01-01T00:00:00Z', '2026-01-02T00:00:00Z'),
                       ('idle', 'app', 'Fix', '', 'Queued', NULL, NULL, NULL, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')
                """);
        }

        await SchemaMigrator.MigrateAsync(db.Database, [.. MasterSchema.Migrations], Ct);

        var tasks = new TaskStore(db.Database, TimeProvider.System);
        var old = (await tasks.GetAsync("old", Ct))!;
        Assert.Equal((1.234567m, 100L, 50L), (old.CostUsd, old.InputTokens, old.OutputTokens));
        var idle = (await tasks.GetAsync("idle", Ct))!;
        Assert.Equal(((decimal?)null, (long?)null), (idle.CostUsd, idle.InputTokens));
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
        await _registry.RegisterAsync(new RegisterRequest("intruder", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);

        await ApplyAsync("intruder", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded));

        Assert.Equal(SwarmTaskStatus.Assigned, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(["Assigned"], (await _tasks.GetEventsAsync(task.Id, Ct)).Select(e => e.Kind));
    }

    [Fact]
    public async Task Queued_task_is_stopped_on_the_master_alone_and_continued_by_queueing_it_again()
    {
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);

        Assert.Equal(ControlOutcome.Done, await _control.StopAsync(task.Id, Ct));

        Assert.Equal(SwarmTaskStatus.Stopped, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Empty(await OutboxAsync());
        Assert.False(await _control.IsStoppingAsync(task.Id, Ct));

        // Stopped, it is not assigned however many workers wait.
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));

        Assert.Equal(ControlOutcome.Done, await _control.ContinueAsync(task.Id, Ct));
        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
    }

    [Fact]
    public async Task Running_task_is_stopped_by_telling_its_worker_and_keeps_its_working_copy()
    {
        var task = await RunningTaskAsync();

        Assert.Equal(ControlOutcome.Done, await _control.StopAsync(task.Id, Ct));

        var cancel = Assert.Single(await OutboxAsync(), c => c.Envelope.Type == MessageTypes.CancelTask);
        Assert.Equal(Subjects.WorkerCommands("w1"), cancel.Subject);
        Assert.Equal(task.Id, cancel.Envelope.PayloadAs<CancelTask>().TaskId);
        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Stopped, view.Status);
        Assert.Equal("w1", view.WorkerId);
        Assert.Equal("s-1", view.SessionId);

        // It leaves its worker free: another task is taken at once.
        var other = await _tasks.CreateAsync("app", "Other", "", Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(SwarmTaskStatus.Assigned, (await _tasks.GetAsync(other.Id, Ct))!.Status);

        // Until the worker says the run ended, nothing more is done with the task.
        Assert.True(await _control.IsStoppingAsync(task.Id, Ct));
        Assert.Equal(ControlOutcome.StillStopping, await _control.ContinueAsync(task.Id, Ct));
        Assert.Equal(ControlOutcome.StillStopping, await _control.RequeueAsync(task.Id, Ct));
        Assert.Equal(ControlOutcome.StillStopping, await _control.CancelAsync(task.Id, Ct));

        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled, [], "s-1", 2, Error: "The session was cancelled."));

        view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Stopped, view.Status);
        Assert.Null(view.Error);
        Assert.False(await _control.IsStoppingAsync(task.Id, Ct));
        Assert.DoesNotContain(await OutboxAsync(), c => c.Envelope.Type == MessageTypes.ReleaseTask);
    }

    [Fact]
    public async Task Stopped_task_is_continued_in_its_own_session_on_its_worker()
    {
        var task = await StoppedTaskAsync();

        Assert.Equal(ControlOutcome.Done, await _control.ContinueAsync(task.Id, Ct));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Assigned, view.Status);
        Assert.Equal("w1", view.WorkerId);
        var proceed = (await OutboxAsync()).Last();
        Assert.Equal(Subjects.WorkerCommands("w1"), proceed.Subject);
        Assert.Equal(MessageTypes.ContinueTask, proceed.Envelope.Type);
        Assert.Equal(TaskControl.ContinueMessage, proceed.Envelope.PayloadAs<ContinueTask>().Message);
    }

    [Fact]
    public async Task Stopped_task_goes_back_to_the_queue_with_its_working_copy_dropped_and_its_pushes_kept()
    {
        var task = await RunningTaskAsync();
        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")], "s-1"));
        await ReviewReworkAsync(task.Id);
        await _control.StopAsync(task.Id, Ct);
        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled, [], "s-1"));

        Assert.Equal(ControlOutcome.Done, await _control.RequeueAsync(task.Id, Ct));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Queued, view.Status);
        Assert.Null(view.WorkerId);
        Assert.Null(view.SessionId);
        Assert.Equal("abc123", Assert.Single(await _tasks.GetChangesAsync(task.Id, Ct)).CommitSha);
        var release = (await OutboxAsync()).Last();
        Assert.Equal((Subjects.WorkerCommands("w1"), MessageTypes.ReleaseTask), (release.Subject, release.Envelope.Type));

        // Planned anew, on any worker.
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        await _registry.RemoveAsync("w1", Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal("w2", (await _tasks.GetAsync(task.Id, Ct))!.WorkerId);
    }

    [Fact]
    public async Task Stopped_task_is_cancelled_with_its_working_copy_dropped_until_a_person_starts_it_again()
    {
        var task = await StoppedTaskAsync();

        Assert.Equal(ControlOutcome.Done, await _control.CancelAsync(task.Id, Ct));

        Assert.Equal(SwarmTaskStatus.Cancelled, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(MessageTypes.ReleaseTask, (await OutboxAsync()).Last().Envelope.Type);
        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(RetryOutcome.Queued, await _tasks.RetryAsync(task.Id, Ct));
    }

    [Fact]
    public async Task Task_stopped_before_its_session_started_is_queued_again_by_continuing_it()
    {
        var task = await AssignedTaskAsync();
        Assert.Equal(ControlOutcome.Done, await _control.StopAsync(task.Id, Ct));
        Assert.Equal(MessageTypes.CancelTask, (await OutboxAsync()).Last().Envelope.Type);
        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled));

        Assert.Equal(ControlOutcome.Done, await _control.ContinueAsync(task.Id, Ct));

        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(MessageTypes.ReleaseTask, (await OutboxAsync()).Last().Envelope.Type);
        Assert.DoesNotContain(await OutboxAsync(), c => c.Envelope.Type == MessageTypes.ContinueTask);
    }

    [Fact]
    public async Task Task_stopped_while_a_review_is_worked_in_is_continued_in_its_session()
    {
        var task = await RunningTaskAsync();
        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")], "s-1"));
        await ReviewReworkAsync(task.Id);
        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.ToolUse, "Edit"));

        Assert.Equal(ControlOutcome.Done, await _control.StopAsync(task.Id, Ct));
        await ApplyAsync("w1", task.Id, 5, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled, [], "s-1"));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Stopped, view.Status);
        Assert.Equal("abc123", Assert.Single(await _tasks.GetChangesAsync(task.Id, Ct)).CommitSha);
        Assert.Equal(ControlOutcome.Done, await _control.ContinueAsync(task.Id, Ct));
        Assert.Equal(MessageTypes.ContinueTask, (await OutboxAsync()).Last().Envelope.Type);
    }

    [Fact]
    public async Task Result_that_comes_in_before_the_stop_is_taken_in_and_the_late_echo_of_the_stop_is_ignored()
    {
        var task = await RunningTaskAsync();
        await _control.StopAsync(task.Id, Ct);

        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")], "s-1"));
        Assert.Equal(SwarmTaskStatus.InReview, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.False(await _control.IsStoppingAsync(task.Id, Ct));

        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled, [], "s-1"));

        Assert.Equal(SwarmTaskStatus.InReview, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.DoesNotContain(await OutboxAsync(), c => c.Envelope.Type == MessageTypes.ReleaseTask);
    }

    [Fact]
    public async Task Stop_and_the_ways_out_of_it_apply_only_in_their_states()
    {
        var task = await RunningTaskAsync();
        Assert.Equal(ControlOutcome.WrongState, await _control.ContinueAsync(task.Id, Ct));
        Assert.Equal(ControlOutcome.WrongState, await _control.RequeueAsync(task.Id, Ct));
        Assert.Equal(ControlOutcome.WrongState, await _control.CancelAsync(task.Id, Ct));

        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc123")], "s-1"));
        Assert.Equal(ControlOutcome.WrongState, await _control.StopAsync(task.Id, Ct));

        await _control.StopAsync((await StoppedTaskAsync()).Id, Ct);
        Assert.Equal(ControlOutcome.NotFound, await _control.StopAsync("nobody", Ct));
    }

    [Fact]
    public async Task Task_whose_agent_asks_a_person_waits_for_the_answers_and_leaves_its_worker_free()
    {
        var task = await RunningTaskAsync();

        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.AwaitingAnswers, [], "s-1", 2, Questions: Questions()));

        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.AwaitingAnswer, view.Status);
        Assert.Equal("w1", view.WorkerId);
        Assert.DoesNotContain(await OutboxAsync(), c => c.Envelope.Type == MessageTypes.ReleaseTask);
        var asked = await _questions.ListAsync(task.Id, Ct);
        Assert.Equal(["format", "extras"], asked.Select(q => q.Id));
        Assert.All(asked, q => Assert.True(q.IsOpen && q.Round == 1));
        Assert.Equal("Markdown", asked[0].Options[0].Label);
        Assert.True(asked[1].MultiSelect);
        Assert.Equal("- Which format?\n- What else?", (await _tasks.GetEventsAsync(task.Id, Ct))[^1].Summary);
        var attention = Assert.Single(await _attention.ListAsync(Ct));
        Assert.Equal(SwarmTaskStatus.AwaitingAnswer, attention.Status);

        // Its worker is free for another task meanwhile.
        var other = await _tasks.CreateAsync("app", "Other", "", Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal("w1", (await _tasks.GetAsync(other.Id, Ct))!.WorkerId);
    }

    [Fact]
    public async Task Answers_continue_the_session_that_asked()
    {
        var task = await AwaitingTaskAsync();

        var result = await _questions.AnswerAsync(task.Id, [new("format", ["md"]), new("extras", ["usage", "faq"], "  Keep it short. ")], Ct);

        Assert.Equal(AnswerOutcome.Sent, result.Outcome);
        var view = (await _tasks.GetAsync(task.Id, Ct))!;
        Assert.Equal(SwarmTaskStatus.Assigned, view.Status);
        var proceed = (await OutboxAsync()).Last();
        Assert.Equal((Subjects.WorkerCommands("w1"), MessageTypes.ContinueTask), (proceed.Subject, proceed.Envelope.Type));
        Assert.Equal(
            "A person answered your questions:\n\n- Which format?\n  Answer: Markdown\n\n- What else?\n  Answer: Usage; FAQ\n  Note: Keep it short.\n\nCarry on with the task with these decisions.",
            proceed.Envelope.PayloadAs<ContinueTask>().Message);
        var answered = await _questions.ListAsync(task.Id, Ct);
        Assert.All(answered, q => Assert.False(q.IsOpen));
        Assert.Equal(["usage", "faq"], answered[1].Chosen);
        Assert.Equal("Keep it short.", answered[1].Note);
        Assert.Equal(TaskEvents.Answered, (await _tasks.GetEventsAsync(task.Id, Ct))[^1].Kind);

        Assert.Equal(AnswerOutcome.NotAwaiting, (await _questions.AnswerAsync(task.Id, [new("format", ["md"]), new("extras", [])], Ct)).Outcome);
    }

    [Theory]
    [InlineData("format", "", "'format' takes exactly one option.")]
    [InlineData("format", "md,txt", "'format' takes exactly one option.")]
    [InlineData("format", "pdf", "'pdf' is not an option of 'format'.")]
    [InlineData("other", "md", "'other' is not an open question of the task.")]
    public async Task Answers_that_do_not_fit_the_questions_are_refused(string questionId, string chosen, string error)
    {
        var task = await AwaitingTaskAsync();
        var choice = chosen.Split(',', StringSplitOptions.RemoveEmptyEntries);

        var result = await _questions.AnswerAsync(task.Id, [new(questionId, choice), new("extras", [])], Ct);

        Assert.Equal(new AnswerResult(AnswerOutcome.Invalid, error), result);
        Assert.Equal(SwarmTaskStatus.AwaitingAnswer, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal("'extras' is not answered.", (await _questions.AnswerAsync(task.Id, [new("format", ["md"])], Ct)).Error);
        Assert.Equal(AnswerOutcome.NotFound, (await _questions.AnswerAsync("nobody", [], Ct)).Outcome);
    }

    [Fact]
    public async Task Answers_for_a_task_whose_worker_left_queue_it_with_them_for_a_new_session()
    {
        var task = await AwaitingTaskAsync();
        await _registry.RemoveAsync("w1", Ct);
        Assert.Equal(SwarmTaskStatus.AwaitingAnswer, (await _tasks.GetAsync(task.Id, Ct))!.Status);

        Assert.Equal(AnswerOutcome.Sent, (await _questions.AnswerAsync(task.Id, [new("format", ["txt"]), new("extras", [])], Ct)).Outcome);

        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        await _registry.RegisterAsync(new RegisterRequest("w2", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        var assign = (await OutboxAsync()).Last().Envelope.PayloadAs<AssignTask>();
        Assert.Null(assign.ResumeSessionId);
        Assert.Contains(TaskQuestions.AnswersForNewSession, assign.Description, StringComparison.Ordinal);
        Assert.Contains("Answer: Plain text", assign.Description, StringComparison.Ordinal);
        Assert.Contains("Answer: none of the options", assign.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_ask_of_a_task_is_a_round_of_its_own()
    {
        var task = await AwaitingTaskAsync();
        await _questions.AnswerAsync(task.Id, [new("format", ["md"]), new("extras", [])], Ct);
        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started));

        await ApplyAsync("w1", task.Id, 5, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.AwaitingAnswers, [], "s-1", 1, Questions: Questions()[..1]));

        var all = await _questions.ListAsync(task.Id, Ct);
        Assert.Equal([2, 1, 1], all.Select(q => q.Round));
        Assert.True(all[0].IsOpen);
        Assert.Equal(AnswerOutcome.Sent, (await _questions.AnswerAsync(task.Id, [new("format", ["txt"])], Ct)).Outcome);
    }

    [Fact]
    public async Task Task_waiting_for_answers_can_be_queued_again_instead()
    {
        var task = await AwaitingTaskAsync();

        Assert.Equal(ControlOutcome.Done, await _control.RequeueAsync(task.Id, Ct));

        Assert.Equal(SwarmTaskStatus.Queued, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(MessageTypes.ReleaseTask, (await OutboxAsync()).Last().Envelope.Type);
        Assert.Equal(AnswerOutcome.NotAwaiting, (await _questions.AnswerAsync(task.Id, [new("format", ["md"]), new("extras", [])], Ct)).Outcome);
    }

    [Fact]
    public async Task Task_waiting_for_answers_can_be_cancelled_instead()
    {
        var task = await AwaitingTaskAsync();

        Assert.Equal(ControlOutcome.Done, await _control.CancelAsync(task.Id, Ct));

        Assert.Equal(SwarmTaskStatus.Cancelled, (await _tasks.GetAsync(task.Id, Ct))!.Status);
        Assert.Equal(MessageTypes.ReleaseTask, (await OutboxAsync()).Last().Envelope.Type);
    }

    [Fact]
    public async Task Waiting_for_answers_without_a_question_fails_the_task()
    {
        var task = await RunningTaskAsync();

        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.AwaitingAnswers, [], "s-1"));

        Assert.Equal(SwarmTaskStatus.Failed, (await _tasks.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Cancelled_task_is_deleted_with_its_events_and_decisions_but_its_usage_stays()
    {
        var task = await AwaitingTaskAsync();
        await ApplyAsync("w1", task.Id, 4, MessageTypes.TaskUsage, new TaskUsage(task.Id, "m1", "claude-haiku-5-5", 1000, 100, 10_000, 200));
        await _control.CancelAsync(task.Id, Ct);
        var other = await _tasks.CreateAsync("app", "Other", "", Ct);
        Assert.NotEmpty(await _tasks.GetEventsAsync(task.Id, Ct));
        Assert.NotEmpty(await _questions.ListAsync(task.Id, Ct));

        Assert.Equal(ControlOutcome.Done, await _deletion.DeleteAsync(task.Id, Ct));

        Assert.Null(await _tasks.GetAsync(task.Id, Ct));
        Assert.NotNull(await _tasks.GetAsync(other.Id, Ct));
        await using var connection = await _db.Database.OpenAsync(Ct);
        foreach (var table in new[] { "task_events", "task_changes", "task_repositories", "task_questions" })
        {
            Assert.Equal(0, await connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE task_id = @id", new { id = task.Id }));
        }

        Assert.Equal(1, await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM message_usage WHERE task_id = @id", new { id = task.Id }));
        var release = (await OutboxAsync()).Last();
        Assert.Equal(MessageTypes.ReleaseTask, release.Envelope.Type);
        Assert.Equal(Subjects.WorkerCommands("w1"), release.Subject);
    }

    [Fact]
    public async Task Done_and_failed_tasks_can_be_deleted_and_an_unknown_one_is_not_found()
    {
        var failed = await RunningTaskAsync();
        var done = await _tasks.CreateAsync("app", "Done", "", Ct);
        await ApplyAsync("w1", failed.Id, 3, MessageTypes.TaskResult, new TaskResult(failed.Id, TaskOutcome.Failed, [], "s-1", Error: "Broke."));
        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync("UPDATE tasks SET status = @done WHERE id = @id", new { done = SwarmTaskStatus.Done, id = done.Id });
        }

        Assert.Equal(ControlOutcome.Done, await _deletion.DeleteAsync(done.Id, Ct));
        Assert.Equal(ControlOutcome.Done, await _deletion.DeleteAsync(failed.Id, Ct));
        Assert.Equal(ControlOutcome.NotFound, await _deletion.DeleteAsync(failed.Id, Ct));
        Assert.Empty(await _tasks.ListAsync(Ct));
    }

    [Fact]
    public async Task Task_that_has_not_finished_is_not_deleted()
    {
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        Assert.Equal(ControlOutcome.WrongState, await _deletion.DeleteAsync(task.Id, Ct));

        await _scheduler.AssignQueuedAsync(Ct);
        Assert.Equal(ControlOutcome.WrongState, await _deletion.DeleteAsync(task.Id, Ct));

        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started));
        Assert.Equal(ControlOutcome.WrongState, await _deletion.DeleteAsync(task.Id, Ct));

        await ApplyAsync("w1", task.Id, 2, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.AwaitingAnswers, [], "s-1", 2, Questions: Questions()));
        Assert.Equal(ControlOutcome.WrongState, await _deletion.DeleteAsync(task.Id, Ct));

        var inReview = await RunningTaskAsync();
        await ApplyAsync("w1", inReview.Id, 3, MessageTypes.TaskResult, new TaskResult(inReview.Id, TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/x", "abc")], "s-1"));
        Assert.Equal(ControlOutcome.WrongState, await _deletion.DeleteAsync(inReview.Id, Ct));

        Assert.NotNull(await _tasks.GetAsync(task.Id, Ct));
        Assert.NotNull(await _tasks.GetAsync(inReview.Id, Ct));
    }

    private static AgentQuestion[] Questions() =>
    [
        new("format", "Which format?", [new QuestionOption("md", "Markdown", Recommended: true), new QuestionOption("txt", "Plain text")], Context: "Read on the forge."),
        new("extras", "What else?", [new QuestionOption("usage", "Usage", Recommended: true), new QuestionOption("faq", "FAQ")], MultiSelect: true),
    ];

    private async Task<TaskView> AwaitingTaskAsync()
    {
        var task = await RunningTaskAsync();
        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.AwaitingAnswers, [], "s-1", 2, Questions: Questions()));
        return task;
    }

    private async Task<TaskView> RunningTaskAsync()
    {
        var task = await AssignedTaskAsync();
        await ApplyAsync("w1", task.Id, 1, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started));
        await ApplyAsync("w1", task.Id, 2, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.SessionStarted, SessionId: "s-1"));
        return task;
    }

    private async Task<TaskView> StoppedTaskAsync()
    {
        var task = await RunningTaskAsync();
        await _control.StopAsync(task.Id, Ct);
        await ApplyAsync("w1", task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Cancelled, [], "s-1"));
        return task;
    }

    // As the forge synchronizer does when a review asks for changes.
    private async Task ReviewReworkAsync(string taskId)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync("UPDATE tasks SET status = @assigned WHERE id = @taskId", new { assigned = SwarmTaskStatus.Assigned, taskId });
    }

    private static CancellationToken Ct =>
 TestContext.Current.CancellationToken;

    private async Task<TaskView> AssignedTaskAsync()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], AgentAuth.ApiKey), Ct);
        var task = await _tasks.CreateAsync("app", "Fix", "", Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        return task;
    }

    private async Task<InboxDecision> ApplyAsync<T>(string sender, string taskId, long seq, string type, T payload) =>
        await _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), sender, taskId, seq, type, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(await TestEvents.CurrentAsync(_db.Database, taskId, payload, Ct))),
            _events.HandleAsync,
            Ct);

    private async Task<List<(string Subject, Envelope Envelope)>> OutboxAsync()
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var rows = await connection.QueryAsync<(string Subject, byte[] Body)>("SELECT subject, body FROM outbox ORDER BY rowid");
        return rows.Select(r => (r.Subject, ProtocolJson.Deserialize<Envelope>(r.Body))).ToList();
    }
}
