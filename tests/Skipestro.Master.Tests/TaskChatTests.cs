using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Master.Catalog;
using Skipestro.Master.Events;
using Skipestro.Master.Forges;
using Skipestro.Master.Scheduling;
using Skipestro.Master.Tasks;
using Skipestro.Master.Usage;
using Skipestro.Master.Workers;
using Skipestro.Messaging;
using Skipestro.Messaging.Tests;

namespace Skipestro.Master.Tests;

public sealed class TaskChatTests : IAsyncLifetime
{
    private readonly AgentDrafts _drafts = new();
    private readonly Dictionary<string, long> _seq = [];
    private TestDatabase _db = null!;
    private TaskStore _tasks = null!;
    private TaskControl _control = null!;
    private TaskChat _chat = null!;
    private Scheduler _scheduler = null!;
    private WorkerRegistry _registry = null!;
    private InboxProcessor _inbox = null!;
    private WorkerEventApplier _events = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(new MasterOptions { Repositories = { ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git", BaseBranch = "main" } } });
        var outbox = new Outbox("master", TimeProvider.System);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _control = new TaskControl(_db.Database, outbox, TimeProvider.System);
        var forges = new FakeForges([]);
        _chat = new TaskChat(_db.Database, _control, new TaskReview(_db.Database, forges, _control, NullLogger<TaskReview>.Instance), new TaskComments(_db.Database, forges), _drafts);
        _registry = new WorkerRegistry(_db.Database, options, TimeProvider.System);
        _scheduler = new Scheduler(_db.Database, outbox, new FakeCatalog(options.Value), options, TimeProvider.System, NullLogger<Scheduler>.Instance);
        _inbox = new InboxProcessor(_db.Database, new Inbox(TimeProvider.System), outbox);
        _events = new WorkerEventApplier(outbox, new UsagePricing(options), TimeProvider.System, NullLogger<WorkerEventApplier>.Instance, _drafts);
        await _registry.RegisterAsync(new RegisterRequest("w1", Protocol.Version, ["app"], [WorkerComponent.Agent("claude")]), Ct);
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    [Fact]
    public async Task Log_of_a_task_reads_as_a_conversation()
    {
        var id = await RunningAsync();
        var whole = new string('x', TaskEvents.MaxSummaryLength + 1);
        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.AgentMessage, whole));
        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.ToolUse, "Read", Detail: "a.txt"));
        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.AgentMessage, TerminalWait.Question));
        await SendAsync(id, "p-1", "Use the other one.");

        var chat = await GetAsync(id);

        Assert.Equal(
            [
                (ChatKinds.Task, "Do it.", null),
                (ChatKinds.Event, "Given to w1", null),
                (ChatKinds.Agent, whole, null),
                (ChatKinds.Tool, "Read", "a.txt"),
                (ChatKinds.Question, TerminalWait.Question, null),
                (ChatKinds.Person, "Use the other one.", null),
            ],
            chat.Items.Select(i => (i.Kind, i.Text, i.Detail)));

        // What a person writes is no answer in the terminal.
        Assert.Equal((true, true, null, "w1"), (chat.Working, chat.Waiting, chat.Closed, chat.WorkerId));
        Assert.Equal(TaskEvents.MaxSummaryLength, (await _tasks.GetEventsAsync(id, Ct)).Max(e => e.Summary?.Length));
        Assert.Null(await _chat.GetAsync("nobody", 0, Ct));
    }

    [Fact]
    public async Task Message_goes_to_an_agent_at_work_once_and_is_marked_when_read()
    {
        var id = await RunningAsync();
        await SendAsync(id, "p-1", " Rename it. ");
        await SendAsync(id, "p-1", "Rename it.");

        Assert.Equal(new TellAgent(id, "p-1", "Rename it.", 1), Assert.Single(await SentAsync<TellAgent>(MessageTypes.TellAgent)));
        var last = (await GetAsync(id)).Items[^1];
        Assert.Null(last.ReadAt);

        await ApplyAsync(id, MessageTypes.MessageRead, new MessageRead(id, "p-1", 1));

        // Told again although it is not new, since it was read meanwhile.
        var later = Assert.Single((await _chat.GetAsync(id, last.Id, Ct))!.Items);
        Assert.Equal((last.Id, "p-1"), (later.Id, later.MessageId));
        Assert.NotNull(later.ReadAt);
    }

    [Fact]
    public async Task Message_not_read_before_the_run_ended_sets_the_agent_to_work_on_it()
    {
        var id = await RunningAsync();
        await SendAsync(id, "p-1", "One.");
        await SendAsync(id, "p-2", "Two.");

        await ApplyAsync(id, MessageTypes.TaskResult, new TaskResult(id, TaskOutcome.Succeeded, [], "s-1", Report: "Done."));

        Assert.Equal(new ContinueTask(id, "One.\n\nTwo."), Assert.Single(await SentAsync<ContinueTask>(MessageTypes.ContinueTask)));
        Assert.Equal(SwarmTaskStatus.Assigned, (await GetAsync(id)).Status);

        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.SessionStarted, SessionId: "s-1"));
        Assert.All((await GetAsync(id)).Items.Where(i => i.Kind == ChatKinds.Person), i => Assert.NotNull(i.ReadAt));

        await ApplyAsync(id, MessageTypes.TaskResult, new TaskResult(id, TaskOutcome.Succeeded, [], "s-1", Report: "Done."));
        Assert.Equal(SwarmTaskStatus.InReview, (await GetAsync(id)).Status);
    }

    [Fact]
    public async Task Task_that_is_not_worked_on_goes_back_to_work_only_if_the_message_says_so()
    {
        var id = await RunningAsync();
        await ApplyAsync(id, MessageTypes.TaskResult, new TaskResult(id, TaskOutcome.Succeeded, [], "s-1", Report: "Done."));
        Assert.Equal(TaskChat.NotWorking, (await _chat.SendAsync(id, new SendMessageRequest("p-1", "Rename it."), Ct)).Error);
        Assert.False((await GetAsync(id)).Working);

        await SendAsync(id, "p-1", "Rename it.", resume: true);
        Assert.Equal(TaskReview.Remarks + "Rename it.", (await SentAsync<ContinueTask>(MessageTypes.ContinueTask))[^1].Message);

        await _control.StopAsync(id, Ct);
        Assert.Contains("not confirmed", (await _chat.SendAsync(id, new SendMessageRequest("p-2", "Go on.", true), Ct)).Error, StringComparison.Ordinal);
        await ApplyAsync(id, MessageTypes.TaskResult, new TaskResult(id, TaskOutcome.Cancelled, [], "s-1"));
        Assert.Equal(TaskChat.NotWorking, (await _chat.SendAsync(id, new SendMessageRequest("p-2", "Go on."), Ct)).Error);
        await SendAsync(id, "p-2", "Go on.", resume: true);
        Assert.Equal($"{TaskControl.ContinueMessage}\n\nGo on.", (await SentAsync<ContinueTask>(MessageTypes.ContinueTask))[^1].Message);
    }

    [Fact]
    public async Task Message_for_a_queued_task_is_in_the_prompt_of_its_session_and_of_the_next_if_that_never_started()
    {
        var id = (await _tasks.CreateAsync("app", "Fix", "Do it.", Ct)).Id;
        await SendAsync(id, "p-1", "Mind the tests.");
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync(id, MessageTypes.TaskResult, new TaskResult(id, TaskOutcome.Failed, [], Error: "Not started."));
        Assert.Contains("ended", (await _chat.SendAsync(id, new SendMessageRequest("p-2", "Again.", true), Ct)).Error, StringComparison.Ordinal);

        await _tasks.RetryAsync(id, Ct);
        await _scheduler.AssignQueuedAsync(Ct);

        var assigned = await SentAsync<AssignTask>(MessageTypes.AssignTask);
        Assert.Equal(2, assigned.Count);
        Assert.All(assigned, a => Assert.EndsWith("Mind the tests.", a.Description, StringComparison.Ordinal));
        Assert.Empty(await SentAsync<TellAgent>(MessageTypes.TellAgent));
    }

    [Fact]
    public async Task What_the_agent_is_writing_is_shown_until_the_message_has_come_whole()
    {
        var id = await RunningAsync();
        _drafts.Set("w1", new MessageDraft(id, "m-1", "Loo", 1));
        Assert.Equal("Loo", (await GetAsync(id)).Draft);

        // Of a worker that does not have the task, or of a run the master has replaced.
        _drafts.Set("w2", new MessageDraft(id, "m-2", "Forged", 1));
        Assert.Equal("Loo", (await GetAsync(id)).Draft);

        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.AgentMessage, "Look.", MessageId: "m-1"));
        Assert.Null((await GetAsync(id)).Draft);
        _drafts.Set("w1", new MessageDraft(id, "m-1", "Look", 1));
        Assert.Null((await GetAsync(id)).Draft);
        _drafts.Set("w1", new MessageDraft(id, "m-3", "Old", 0));
        Assert.Null((await GetAsync(id)).Draft);
    }

    [Theory]
    [InlineData("p 1", "Text")]
    [InlineData(null, "Text")]
    [InlineData("p-1", " ")]
    public async Task Message_without_an_id_or_a_text_is_refused(string? message, string text)
    {
        var id = await RunningAsync();

        Assert.Equal(ControlOutcome.Refused, (await _chat.SendAsync(id, new SendMessageRequest(message, text), Ct)).Outcome);
        Assert.Equal(ControlOutcome.Refused, (await _chat.SendAsync(id, new SendMessageRequest("p-1", new string('x', TaskChat.MaxLength + 1)), Ct)).Outcome);
        Assert.Equal(ControlOutcome.NotFound, (await _chat.SendAsync("nobody", new SendMessageRequest("p-1", "Text"), Ct)).Outcome);
    }

    [Fact]
    public async Task Agent_that_reads_nothing_is_not_sent_messages_without_end()
    {
        var id = await RunningAsync();
        for (var i = 0; i < 5; i++)
        {
            await SendAsync(id, $"p-{i}", new string('x', TaskChat.MaxLength));
        }

        Assert.Contains("not read", (await _chat.SendAsync(id, new SendMessageRequest("p-5", "One more."), Ct)).Error, StringComparison.Ordinal);
    }

    private async Task<string> RunningAsync()
    {
        var id = (await _tasks.CreateAsync("app", "Fix", "Do it.", Ct)).Id;
        await _scheduler.AssignQueuedAsync(Ct);
        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.Started));
        await ApplyAsync(id, MessageTypes.TaskProgress, new TaskProgress(id, ProgressKind.SessionStarted, SessionId: "s-1"));
        return id;
    }

    private async Task<ChatView> GetAsync(string id) => (await _chat.GetAsync(id, 0, Ct))!;

    private async Task SendAsync(string id, string message, string text, bool resume = false) =>
        Assert.Equal(ReviewDecision.Done, await _chat.SendAsync(id, new SendMessageRequest(message, text, resume), Ct));

    private async Task ApplyAsync<T>(string id, string type, T payload)
    {
        var seq = _seq[id] = _seq.GetValueOrDefault(id) + 1;
        await _inbox.ProcessAsync(
            new Envelope(Guid.NewGuid(), "w1", id, seq, type, Protocol.Version, DateTimeOffset.UtcNow, ProtocolJson.ToElement(await TestEvents.CurrentAsync(_db.Database, id, payload, Ct))),
            _events.HandleAsync,
            Ct);
    }

    private async Task<List<T>> SentAsync<T>(string type)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        var bodies = await connection.QueryAsync<byte[]>("SELECT body FROM outbox ORDER BY rowid");
        return bodies.Select(b => ProtocolJson.Deserialize<Envelope>(b)).Where(e => e.Type == type).Select(e => e.PayloadAs<T>()).ToList();
    }
}
