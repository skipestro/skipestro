using System.Globalization;
using Dapper;
using Skipestro.Contracts;
using Skipestro.Master.Events;
using Skipestro.Master.Forges;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Tasks;

/// <summary>
/// The conversation with a task's agent. <paramref name="Working"/> is set while a message reaches the agent without setting the task to work
/// anew, <paramref name="Waiting"/> while the agent asks for something in its terminal, <paramref name="Closed"/> says why nothing can be written.
/// <paramref name="Draft"/> is what the agent is writing just now.
/// </summary>
public sealed record ChatView(
    string Title,
    string Status,
    bool Working,
    bool Waiting,
    string? Closed,
    string? WorkerId,
    string? Agent,
    IReadOnlyList<ChatItem> Items,
    string? Draft);

/// <summary>
/// One item of a conversation, the later the higher its <paramref name="Id"/>. <paramref name="Kind"/> is one of <see cref="ChatKinds"/>;
/// <paramref name="Detail"/> is what a tool was used on. A person's message has the <paramref name="MessageId"/> its sender gave it, and
/// <paramref name="ReadAt"/> once the agent took it up; its <paramref name="Comments"/> are those on pull requests that went with it.
/// </summary>
public sealed record ChatItem(
    long Id,
    string Kind,
    string? Text,
    DateTimeOffset At,
    string? Detail = null,
    string? MessageId = null,
    DateTimeOffset? ReadAt = null,
    IReadOnlyList<SentComment>? Comments = null);

public static class ChatKinds
{
    /// <summary>What the task asks for.</summary>
    public const string Task = "task";
    public const string Agent = "agent";
    public const string Tool = "tool";
    public const string Person = "person";

    /// <summary>The agent waits for an answer in its terminal.</summary>
    public const string Question = "question";

    /// <summary>What happened to the task.</summary>
    public const string Event = "event";
}

/// <summary>Shows a task's log as a conversation with its agent, and gives the agent what a person writes there.</summary>
public sealed class TaskChat(SqliteDatabase database, TaskControl control, TaskReview review, TaskComments comments, AgentDrafts drafts)
{
    /// <summary>The longest message taken, and the most that may wait for an agent to read it, so that all of it fits into one message of NATS.</summary>
    public const int MaxLength = 20_000;
    private const int MaxUnread = 5 * MaxLength;

    /// <summary>The items after the given one, with all messages of people, since those before it may have been read meanwhile; null without such a task.</summary>
    public async Task<ChatView?> GetAsync(string id, long after, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<TaskRow>(
            $"""
            SELECT t.title AS Title, t.description AS Description, t.status AS Status, t.assignment AS Assignment, t.agent AS Agent, t.created_at AS CreatedAt,
                   s.worker_id AS WorkerId, COALESCE(s.stop_pending, 0) AS Stopping,
                   (SELECT e.summary FROM task_events e WHERE e.task_id = t.id AND e.kind <> @person ORDER BY e.id DESC LIMIT 1) AS LastEvent
            FROM tasks t {TaskSessions.JoinShown} WHERE t.id = @id
            """,
            new { id, person = TaskEvents.PersonMessage });
        if (task is null)
        {
            return null;
        }

        var rows = await connection.QueryAsync<EventRow>(
            """
            SELECT id AS Id, message_id AS MessageId, kind AS Kind, summary AS Summary, text AS Text, occurred_at AS At, read_at AS ReadAt, parts AS Parts
            FROM task_events WHERE task_id = @id AND (id > @after OR kind = @person) ORDER BY id
            """,
            new { id, after, person = TaskEvents.PersonMessage });
        var items = rows.Select(ItemOf).OfType<ChatItem>().ToList();
        if (after == 0)
        {
            items.Insert(0, new ChatItem(0, ChatKinds.Task, string.IsNullOrWhiteSpace(task.Description) ? task.Title : task.Description, Parse(task.CreatedAt)));
        }

        var running = task.Status == SwarmTaskStatus.Running;
        return new ChatView(
            task.Title,
            task.Status,
            task.Status is SwarmTaskStatus.Queued or SwarmTaskStatus.Assigned or SwarmTaskStatus.Running,
            running && TerminalWait.Is(task.LastEvent),
            ClosedBy(task.Status, task.Stopping != 0),
            task.WorkerId,
            task.Agent,
            items,
            running && task.WorkerId is not null ? drafts.Find(task.WorkerId, id, task.Assignment)?.Text : null);
    }

    /// <summary>Gives the agent a message in the way the task's state asks for. One that was sent before is not given again.</summary>
    public async Task<ReviewDecision> SendAsync(string id, SendMessageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id is null || !Subjects.IsValidToken(request.Id))
        {
            return Refused("The message needs an id of letters, digits, '-' and '_'.");
        }

        var text = request.Text?.Trim() ?? "";
        if (text.Length == 0 && request.Comments is null or [])
        {
            return Refused("The message is empty.");
        }

        if (text.Length > MaxLength)
        {
            return Refused(TooLong);
        }

        string? status;
        bool stopping;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            (status, stopping) = await connection.QuerySingleOrDefaultAsync<(string?, bool)>(
                $"SELECT t.status, COALESCE(s.stop_pending, 0) FROM tasks t {TaskSessions.JoinOpen} WHERE t.id = @id",
                new { id });
            if (status is null)
            {
                return new ReviewDecision(ControlOutcome.NotFound);
            }

            var known = await connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM task_events WHERE task_id = @id AND kind = @kind AND message_id = @message",
                new { id, kind = TaskEvents.PersonMessage, message = request.Id });
            if (known > 0)
            {
                return ReviewDecision.Done;
            }
        }

        if (ClosedBy(status, stopping) is { } closed)
        {
            return Refused(closed);
        }

        if (status is SwarmTaskStatus.InReview or SwarmTaskStatus.Stopped && !request.Resume)
        {
            return Refused(NotWorking);
        }

        var message = new PersonMessage(request.Id, text);
        if (request.Comments is { Count: > 0 } chosen)
        {
            // Read anew, so that the agent is told what the forge has and not what a caller says it has.
            var there = await comments.GetAsync(id, cancellationToken);
            var taken = there?.Comments.Where(c => chosen.Contains(new CommentReference(c.Repository, c.Id))).ToList() ?? [];
            if (taken.Count < chosen.Distinct().Count())
            {
                return Refused(there?.Error ?? "A comment was edited or deleted since. Look at the comments again.");
            }

            message = new PersonMessage(
                request.Id,
                TaskComments.Message(text, taken),
                new MessageParts(text, taken.ConvertAll(c => new SentComment(c.Repository, c.Id, c.Author, c.Text))));
            if (message.Text.Length > MaxLength)
            {
                return Refused(TooLong);
            }
        }

        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            if (await PersonMessages.UnreadLengthAsync(connection, id) + message.Text.Length > MaxUnread)
            {
                return Refused("The agent has not read what it was sent before. Wait until it has.");
            }
        }

        var decision = status == SwarmTaskStatus.InReview
            ? await review.SendBackAsync(id, message, cancellationToken)
            : new ReviewDecision(await control.TellAsync(id, message, request.Resume, cancellationToken));
        return decision is { Outcome: ControlOutcome.Done or ControlOutcome.NotFound } or { Error: not null }
            ? decision
            : Refused("The task has just changed its state. Send the message again.");
    }

    /// <summary>Why a message would set the task to work anew, which is for the person to say.</summary>
    internal const string NotWorking = "The agent is not working. Send the message with 'resume' to set it to work again.";

    private static readonly string TooLong = $"The message is longer than {MaxLength} characters, its comments included.";

    private static string? ClosedBy(string status, bool stopping) => status switch
    {
        SwarmTaskStatus.Draft => "The task is a draft: no agent has it yet.",
        SwarmTaskStatus.Done or SwarmTaskStatus.Failed or SwarmTaskStatus.Cancelled => "The task has ended.",
        SwarmTaskStatus.Stopped when stopping => "The worker has not confirmed the stop yet.",
        _ => null,
    };

    private static ChatItem? ItemOf(EventRow row)
    {
        var at = Parse(row.At);
        var text = row.Text ?? row.Summary;
        if (row.Kind == TaskEvents.PersonMessage)
        {
            var parts = PersonMessages.PartsOf(row.Parts);
            return new ChatItem(row.Id, ChatKinds.Person, parts?.Text ?? text, at, MessageId: row.MessageId, ReadAt: row.ReadAt is null ? null : Parse(row.ReadAt), Comments: parts?.Comments);
        }

        if (row.Kind == TaskEvents.AgentMessage)
        {
            return new ChatItem(row.Id, TerminalWait.Is(row.Summary) ? ChatKinds.Question : ChatKinds.Agent, text, at);
        }

        if (row.Kind == TaskEvents.ToolUse)
        {
            return new ChatItem(row.Id, ChatKinds.Tool, row.Summary, at, row.Text);
        }

        var happened = row.Kind switch
        {
            TaskEvents.Assigned => $"Given to {row.Summary}",
            TaskEvents.DraftQueued => "Queued",
            TaskEvents.Stopped => "Stopped",
            TaskEvents.Continued => "Continued",
            TaskEvents.Requeued => "Queued again",
            TaskEvents.Retried => "Started again",
            TaskEvents.ReviewRequested => "Sent back to the agent",
            TaskEvents.Done => "Done",
            TaskEvents.Cancelled => "Cancelled",
            TaskEvents.ResultPrefix + nameof(TaskOutcome.Succeeded) => "The agent has finished",
            TaskEvents.ResultPrefix + nameof(TaskOutcome.Failed) => "Failed",

            // It only confirms what a person did.
            TaskEvents.ResultPrefix + nameof(TaskOutcome.Cancelled) => null,
            TaskEvents.Reconciled or TaskEvents.BranchUnnamed => row.Summary,
            _ => null,
        };
        if (happened is null)
        {
            return null;
        }

        var why = row.Kind is TaskEvents.Stopped or TaskEvents.Done or TaskEvents.Cancelled || row.Kind.StartsWith(TaskEvents.ResultPrefix, StringComparison.Ordinal) ? text : null;
        return new ChatItem(row.Id, ChatKinds.Event, string.IsNullOrWhiteSpace(why) ? happened : $"{happened}: {why}", at);
    }

    private static ReviewDecision Refused(string error) => new(ControlOutcome.Refused, error);

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);

    private sealed class TaskRow
    {
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";
        public string Status { get; init; } = "";
        public int Assignment { get; init; }
        public string? Agent { get; init; }
        public string? WorkerId { get; init; }
        public long Stopping { get; init; }
        public string? LastEvent { get; init; }
        public string CreatedAt { get; init; } = "";
    }

    private sealed class EventRow
    {
        public long Id { get; init; }
        public string MessageId { get; init; } = "";
        public string Kind { get; init; } = "";
        public string? Summary { get; init; }
        public string? Text { get; init; }
        public string At { get; init; } = "";
        public string? ReadAt { get; init; }
        public string? Parts { get; init; }
    }
}
