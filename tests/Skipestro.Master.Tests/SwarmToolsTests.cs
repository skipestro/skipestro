using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using Skipestro.Contracts;
using Skipestro.Master.Events;
using Skipestro.Master.Forges;
using Skipestro.Master.Mcp;
using Skipestro.Master.Scheduling;
using Skipestro.Master.Tasks;
using Skipestro.Master.Usage;
using Skipestro.Master.Workers;
using Skipestro.Messaging;
using Skipestro.Messaging.Tests;

namespace Skipestro.Master.Tests;

public sealed class SwarmToolsTests : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private TaskStore _store = null!;
    private Scheduler _scheduler = null!;
    private WorkerRegistry _registry = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;
    private SwarmTools _tools = null!;
    private TaskDrafts _drafts = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var outbox = new Outbox("master", TimeProvider.System);
        var options = Options.Create(new MasterOptions
        {
            Repositories = { ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git", BaseBranch = "main" } },
            Mcp = { WaitPollInterval = TimeSpan.FromMilliseconds(20) },
        });
        _store = new TaskStore(_db.Database, TimeProvider.System);
        _registry = new WorkerRegistry(_db.Database, options, TimeProvider.System);
        _scheduler = new Scheduler(_db.Database, outbox, new FakeCatalog(options.Value), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(outbox, new UsagePricing(options), TimeProvider.System, NullLogger<WorkerEventApplier>.Instance);
        var control = new TaskControl(_db.Database, outbox, TimeProvider.System);
        _drafts = new TaskDrafts(_db.Database, new FakeForges([]), new FakeCatalog(options.Value), options, TimeProvider.System);
        _tools = new SwarmTools(
            _store,
            new SessionRuns(_db.Database),
            new TaskCreation(_store, new FakeCatalog(options.Value)),
            _drafts,
            new IssueImport(new FakeForges([]), _drafts, new FakeCatalog(options.Value), options, NullLogger<IssueImport>.Instance),
            control,
            new TaskDeletion(_db.Database, outbox),
            new TaskReview(_db.Database, new FakeForges([]), control, NullLogger<TaskReview>.Instance),
            _registry,
            new FakeCatalog(options.Value),
            options);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Create_task_queues_it_or_names_what_is_wrong()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => _tools.CreateTaskAsync(" ", "", "nope", cancellationToken: Ct));
        Assert.Contains("repository:", error.Message, StringComparison.Ordinal);
        Assert.Contains("title: Required.", error.Message, StringComparison.Ordinal);

        var task = await _tools.CreateTaskAsync(" Fix ", "Do it.", " app ", model: "haiku", cancellationToken: Ct);

        Assert.Equal(("app", "Fix", "Do it.", "haiku", SwarmTaskStatus.Queued), (task.Repository, task.Title, task.Description, task.Model, task.Status));
        Assert.Equal(task.Id, Assert.Single(await _store.ListAsync(Ct)).Id);
    }

    [Fact]
    public void Repositories_are_listed_with_what_a_clone_is_told_by()
    {
        var app = Assert.Single(_tools.ListRepositories().Repositories);

        Assert.Equal(new McpRepository("app", "ssh://git@forge/app.git", "main", null, null), app);
    }

    [Fact]
    public async Task Draft_waits_until_it_is_queued_with_its_spec()
    {
        var creation = new TaskCreation(_store, new FakeCatalog(new MasterOptions { Repositories = { ["app"] = new CatalogRepository { Url = "x" } } }));
        var early = await creation.CreateAsync(new CreateTaskRequest("app", "Fix", null, Branches: new Dictionary<string, string> { ["app"] = "agent/fix" }, Draft: true), Ct);
        Assert.Equal(["draft"], early.Errors.Keys);
        var draft = (await creation.CreateAsync(new CreateTaskRequest("app", "Fix", null, Draft: true), Ct)).Task!;
        Assert.Null(draft.Warning);

        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        Assert.Equal((SwarmTaskStatus.Draft, "", null), ((await _store.GetAsync(draft.Id, Ct))!.Status, draft.Description, draft.WorkerId));
        Assert.Empty(await _tools.ListTasksAsync(cancellationToken: Ct));
        Assert.Equal([draft.Id], (await _tools.ListTasksAsync("drafts", Ct)).Select(t => t.Id));

        var refused = await Assert.ThrowsAsync<McpException>(() => _tools.QueueDraftAsync(draft.Id, "Do it.", branches: new Dictionary<string, string> { ["nope"] = "x" }, cancellationToken: Ct));
        Assert.StartsWith("repository: 'nope'", refused.Message, StringComparison.Ordinal);
        var queued = await _tools.QueueDraftAsync(draft.Id, "Do it.", "Fix the app", model: "haiku", branches: new Dictionary<string, string> { ["app"] = "agent/fix" }, cancellationToken: Ct);

        Assert.Equal((draft.Id, "Fix the app", "Do it.", "haiku", SwarmTaskStatus.Queued), (queued.Id, queued.Title, queued.Description, queued.Model, queued.Status));
        Assert.Equal("agent/fix", Assert.Single(await _store.GetRepositoriesAsync(draft.Id, Ct)).Branch);
        Assert.Equal("The task is no draft.", (await Assert.ThrowsAsync<McpException>(() => _tools.QueueDraftAsync(draft.Id, "Again.", cancellationToken: Ct))).Message);
        await _scheduler.AssignQueuedAsync(Ct);
        Assert.Equal(SwarmTaskStatus.Assigned, (await _store.GetAsync(draft.Id, Ct))!.Status);
    }

    [Fact]
    public async Task Agent_is_named_when_a_task_is_created_or_its_draft_queued()
    {
        Assert.Equal("qwen", (await _tools.CreateTaskAsync("Fix", "", "app", agent: " Qwen ", cancellationToken: Ct)).Agent);
        Assert.Null((await _tools.CreateTaskAsync("Fix", "", "app", cancellationToken: Ct)).Agent);
        var refused = await Assert.ThrowsAsync<McpException>(() => _tools.CreateTaskAsync("Fix", "", "app", agent: "a b", cancellationToken: Ct));
        Assert.StartsWith("agent: 'a b' cannot be", refused.Message, StringComparison.Ordinal);

        var kept = await _store.CreateDraftAsync(TaskTarget.Alone("app"), "Idea", "", null, "qwen", Ct);
        Assert.Equal("qwen", (await _tools.QueueDraftAsync(kept.Id, "Do it.", cancellationToken: Ct)).Agent);
        var changed = await _store.CreateDraftAsync(TaskTarget.Alone("app"), "Idea", "", null, "qwen", Ct);
        Assert.Equal("claude", (await _tools.QueueDraftAsync(changed.Id, "Do it.", agent: "claude", cancellationToken: Ct)).Agent);
    }

    [Fact]
    public async Task Requirements_of_a_draft_stay_unless_others_are_given()
    {
        var refused = await Assert.ThrowsAsync<McpException>(() => _tools.CreateTaskAsync("Fix", "Do it.", "app", requires: ["my tool"], cancellationToken: Ct));
        Assert.Contains("requires: 'my tool' cannot be the name of a component", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["docker"], (await _tools.CreateTaskAsync("Fix", "Do it.", "app", requires: ["docker"], cancellationToken: Ct)).Requires);

        foreach (var (given, kept) in new (string[]?, string[])[] { (null, ["gpu"]), ([], []), (["docker"], ["docker"]) })
        {
            var draft = await _store.CreateDraftAsync(TaskTarget.Alone("app"), "Idea", "", null, null, Ct, ["gpu"]);
            Assert.Equal(kept, (await _tools.QueueDraftAsync(draft.Id, "Do it.", requires: given, cancellationToken: Ct)).Requires);
        }
    }

    [Fact]
    public async Task Import_of_an_issue_that_cannot_be_found_is_refused_with_the_reason() =>
        Assert.Equal(
            "The catalog has no repository 'app' on a forge.",
            (await Assert.ThrowsAsync<McpException>(() => _tools.ImportIssueAsync("7", "app", Ct))).Message);

    [Fact]
    public async Task Draft_without_an_issue_can_be_deleted()
    {
        var draft = await _store.CreateDraftAsync(TaskTarget.Alone("app"), "Idea", "", null, null, Ct);

        Assert.Null(await _tools.ControlTaskAsync(draft.Id, "delete", cancellationToken: Ct));

        Assert.Empty(await _store.ListAsync(Ct));
    }

    [Fact]
    public async Task Decisions_on_a_task_not_in_review_are_refused()
    {
        var task = await _tools.CreateTaskAsync("Queued", "", "app", cancellationToken: Ct);

        foreach (var decide in new Func<string, Task>[]
        {
            id => _tools.AcceptTaskAsync(id, Ct),
            id => _tools.SendBackTaskAsync(id, "Rename it.", Ct),
            id => _tools.DeclineTaskAsync(id, null, Ct),
        })
        {
            Assert.Equal("The task is not in review.", (await Assert.ThrowsAsync<McpException>(() => decide(task.Id))).Message);
            Assert.Equal("There is no task 'nope'.", (await Assert.ThrowsAsync<McpException>(() => decide("nope"))).Message);
        }

        Assert.Equal(SwarmTaskStatus.Queued, (await _store.GetAsync(task.Id, Ct))!.Status);
    }

    [Fact]
    public async Task List_tasks_filters_by_the_task_lists_groups()
    {
        var queued = await _tools.CreateTaskAsync("Queued", "", "app", cancellationToken: Ct);
        var cancelled = await _tools.CreateTaskAsync("Cancelled", "", "app", cancellationToken: Ct);
        await _tools.ControlTaskAsync(cancelled.Id, "stop", cancellationToken: Ct);
        await _tools.ControlTaskAsync(cancelled.Id, "cancel", cancellationToken: Ct);

        Assert.Equal([queued.Id], (await _tools.ListTasksAsync(cancellationToken: Ct)).Select(t => t.Id));
        Assert.Equal([cancelled.Id], (await _tools.ListTasksAsync("finished", Ct)).Select(t => t.Id));
        Assert.Equal(2, (await _tools.ListTasksAsync("all", Ct)).Count);
        var error = await Assert.ThrowsAsync<McpException>(() => _tools.ListTasksAsync("later", Ct));
        Assert.Contains("open, drafts, review, finished, all", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Task_log_is_read_page_by_page()
    {
        var task = await RunningTaskAsync();
        var details = await _tools.GetTaskAsync(task.Id, Ct);
        var all = await _store.GetEventsAsync(task.Id, Ct);
        Assert.Equal(3, all.Count);
        Assert.Equal(all[^1].Id, details.LastEventId);

        var first = await _tools.GetTaskLogAsync(task.Id, limit: 2, cancellationToken: Ct);
        var second = await _tools.GetTaskLogAsync(task.Id, first.NextAfterEventId, 2, Ct);
        var after = await _tools.GetTaskLogAsync(task.Id, second.NextAfterEventId, 2, Ct);

        Assert.Equal((2, true), (first.Events.Count, first.More));
        Assert.Equal((1, false), (second.Events.Count, second.More));
        Assert.Equal(all.Select(e => e.Id), first.Events.Concat(second.Events).Select(e => e.Id));
        Assert.Equal((0, second.NextAfterEventId), (after.Events.Count, after.NextAfterEventId));
        await Assert.ThrowsAsync<McpException>(() => _tools.GetTaskLogAsync(task.Id, limit: 0, cancellationToken: Ct));
        await Assert.ThrowsAsync<McpException>(() => _tools.GetTaskLogAsync("missing", cancellationToken: Ct));
    }

    [Fact]
    public async Task Control_task_does_what_a_person_decided_and_says_why_it_cannot()
    {
        var task = await _tools.CreateTaskAsync("Fix", "", "app", cancellationToken: Ct);

        Assert.Equal("Only a failed or cancelled task can be started again.", (await Assert.ThrowsAsync<McpException>(() => _tools.ControlTaskAsync(task.Id, "retry", cancellationToken: Ct))).Message);
        Assert.Equal("The task is not in a state to cancel.", (await Assert.ThrowsAsync<McpException>(() => _tools.ControlTaskAsync(task.Id, "cancel", cancellationToken: Ct))).Message);
        Assert.Equal("A note goes with retry only.", (await Assert.ThrowsAsync<McpException>(() => _tools.ControlTaskAsync(task.Id, "stop", "now", Ct))).Message);
        await Assert.ThrowsAsync<McpException>(() => _tools.ControlTaskAsync(task.Id, "pause", cancellationToken: Ct));
        await Assert.ThrowsAsync<McpException>(() => _tools.ControlTaskAsync("missing", "stop", cancellationToken: Ct));

        Assert.Equal(SwarmTaskStatus.Stopped, (await _tools.ControlTaskAsync(task.Id, "stop", cancellationToken: Ct))!.Status);
        Assert.Equal(SwarmTaskStatus.Cancelled, (await _tools.ControlTaskAsync(task.Id, "cancel", cancellationToken: Ct))!.Status);
        var retried = await _tools.ControlTaskAsync(task.Id, "retry", "Try the other way.", Ct);
        Assert.Equal(SwarmTaskStatus.Queued, retried!.Status);

        await _tools.ControlTaskAsync(task.Id, "stop", cancellationToken: Ct);
        await _tools.ControlTaskAsync(task.Id, "cancel", cancellationToken: Ct);
        Assert.Null(await _tools.ControlTaskAsync(task.Id, "delete", cancellationToken: Ct));
        Assert.Null(await _store.GetAsync(task.Id, Ct));
    }

    [Fact]
    public async Task Workers_are_listed_with_their_task()
    {
        var task = await RunningTaskAsync();

        var worker = Assert.Single(await _tools.ListWorkersAsync(Ct));

        Assert.Equal(("w1", task.Id), (worker.Id, worker.CurrentTask?.Id));
    }

    [Fact]
    public async Task Wait_returns_at_once_for_a_task_already_settled_with_the_events_after_the_given_one()
    {
        var task = await RunningTaskAsync();
        await _tools.ControlTaskAsync(task.Id, "stop", cancellationToken: Ct);
        var events = await _store.GetEventsAsync(task.Id, Ct);

        var waited = await _tools.WaitForTaskAsync(task.Id, afterEventId: events[1].Id, timeoutSeconds: 600, cancellationToken: Ct);

        Assert.Equal((SwarmTaskStatus.Stopped, false), (waited.Task.Status, waited.TimedOut));
        Assert.Equal(events.Skip(2).Select(e => e.Id), waited.NewEvents.Select(e => e.Id));
        Assert.Equal((events[^1].Id, false), (waited.NextAfterEventId, waited.MoreEvents));
    }

    [Fact]
    public async Task Wait_times_out_while_the_task_stays_as_it_is()
    {
        var task = await _tools.CreateTaskAsync("Fix", "", "app", cancellationToken: Ct);

        var now = await _tools.WaitForTaskAsync(task.Id, timeoutSeconds: 0, cancellationToken: Ct);
        var later = await _tools.WaitForTaskAsync(task.Id, ["Running"], timeoutSeconds: 1, cancellationToken: Ct);

        Assert.Equal((SwarmTaskStatus.Queued, true), (now.Task.Status, now.TimedOut));
        Assert.Equal((SwarmTaskStatus.Queued, true), (later.Task.Status, later.TimedOut));
        Assert.Empty(later.NewEvents);
        Assert.Equal(0, later.NextAfterEventId);
    }

    [Fact]
    public async Task Wait_returns_once_the_task_reaches_a_state_waited_for()
    {
        var task = await _tools.CreateTaskAsync("Fix", "", "app", cancellationToken: Ct);

        var waiting = _tools.WaitForTaskAsync(task.Id, ["Stopped", "Cancelled"], timeoutSeconds: 60, cancellationToken: Ct);
        await Task.Delay(200, Ct);
        Assert.False(waiting.IsCompleted);
        await _tools.ControlTaskAsync(task.Id, "stop", cancellationToken: Ct);
        var waited = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal((SwarmTaskStatus.Stopped, false), (waited.Task.Status, waited.TimedOut));
        Assert.Equal(TaskEvents.Stopped, Assert.Single(waited.NewEvents).Kind);
    }

    [Fact]
    public async Task Wait_refuses_unknown_states_and_timeouts_out_of_range()
    {
        var task = await _tools.CreateTaskAsync("Fix", "", "app", cancellationToken: Ct);

        var state = await Assert.ThrowsAsync<McpException>(() => _tools.WaitForTaskAsync(task.Id, ["Merged"], cancellationToken: Ct));
        await Assert.ThrowsAsync<McpException>(() => _tools.WaitForTaskAsync(task.Id, timeoutSeconds: 601, cancellationToken: Ct));
        await Assert.ThrowsAsync<McpException>(() => _tools.WaitForTaskAsync("missing", cancellationToken: Ct));

        Assert.Contains("Unknown state 'Merged'", state.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runs_are_listed_without_their_reports_and_shown_one_by_one_with_them()
    {
        var task = await RunningTaskAsync();
        var change = new RepositoryChange("app", "agent/x", "abc123");
        var early = await _tools.WaitForTaskAsync(task.Id, timeoutSeconds: 0, cancellationToken: Ct);
        await ApplyAsync(task.Id, 3, MessageTypes.TaskResult, new TaskResult(task.Id, TaskOutcome.Succeeded, [change], "s-1", Report: "Added it."));

        var details = await _tools.GetTaskAsync(task.Id, Ct);

        Assert.Equal((1, null, "Added it.".Length), (Assert.Single(details.Runs).Number, details.Runs[0].Report, details.Runs[0].ReportLength));
        Assert.Equal("Added it.", details.Report);
        Assert.Null(early.Report);
        Assert.Equal("Added it.", (await _tools.WaitForTaskAsync(task.Id, cancellationToken: Ct)).Report);
        var run = await _tools.GetTaskRunAsync(task.Id, 1, Ct);
        Assert.Equal(("Added it.", TaskOutcome.Succeeded), (run.Report, run.Outcome));
        Assert.Equal([change], run.Changes);
        Assert.Equal("The task has no finished run 2.", (await Assert.ThrowsAsync<McpException>(() => _tools.GetTaskRunAsync(task.Id, 2, Ct))).Message);
    }

    private async Task<TaskView> RunningTaskAsync()
    {
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);
        var task = await _tools.CreateTaskAsync("Fix", "", "app", cancellationToken: Ct);
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync(task.Id, 1, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.Started));
        await ApplyAsync(task.Id, 2, MessageTypes.TaskProgress, new TaskProgress(task.Id, ProgressKind.SessionStarted, SessionId: "s-1"));
        return task;
    }

    private async Task<InboxDecision> ApplyAsync<T>(string taskId, long seq, string type, T payload) =>
        await _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), "w1", taskId, seq, type, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(await TestEvents.CurrentAsync(_db.Database, taskId, payload, Ct))),
            _events.HandleAsync,
            Ct);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
