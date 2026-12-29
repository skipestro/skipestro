using System.Data;
using Dapper;
using Skipestro.Contracts;

namespace Skipestro.Master.Tasks;

/// <summary>
/// A task's event log: what its worker reported and what the master did with it, in the order it was
/// written, each in the transaction of the change it records.
/// </summary>
public static class TaskEvents
{
    /// <summary>Longest summary stored per event; agent messages and reviews can be long.</summary>
    public const int MaxSummaryLength = 2000;

    // Reported by the worker: its progress kinds, and its result as "Result:<outcome>".
    public static readonly string Started = nameof(ProgressKind.Started);
    public static readonly string SessionStarted = nameof(ProgressKind.SessionStarted);
    public static readonly string ToolUse = nameof(ProgressKind.ToolUse);
    public static readonly string AgentMessage = nameof(ProgressKind.AgentMessage);
    public const string ResultPrefix = "Result:";

    // Done by the master.
    /// <summary>The scheduler gave the task to a worker; the summary names it.</summary>
    public const string Assigned = "Assigned";

    /// <summary>The draft became a task for an agent.</summary>
    public const string DraftQueued = "DraftQueued";

    /// <summary>A person stopped the task.</summary>
    public const string Stopped = "Stopped";

    /// <summary>A person carried a stopped task on; the summary says where.</summary>
    public const string Continued = "Continued";

    /// <summary>A person queued a stopped task again, to start afresh.</summary>
    public const string Requeued = "Requeued";

    /// <summary>A person started a failed or cancelled task again; the summary is their note, if any.</summary>
    public const string Retried = "Retried";

    /// <summary>A review on the forge or in the master asked for changes and the task went back to work; the summary is what the session is told.</summary>
    public const string ReviewRequested = "ReviewRequested";

    /// <summary>The task was accepted, or all its pull requests were merged; the summary says which.</summary>
    public const string Done = "Done";

    /// <summary>The task was cancelled or declined by a person, or by a pull request closed unmerged; the summary says why.</summary>
    public const string Cancelled = "Cancelled";

    /// <summary>A repository's task branch is not named from its template; the summary says why, and its name.</summary>
    public const string BranchUnnamed = "BranchUnnamed";

    /// <summary>A worker's registration disagreed with the master's records of the task; the summary says what the master did.</summary>
    public const string Reconciled = "Reconciled";

    /// <summary>A person wrote to the task's agent (<see cref="PersonMessages"/>). It is nothing that happened to the task, so it does not count as its last event.</summary>
    public const string PersonMessage = "PersonMessage";

    /// <summary>Kinds after which a worker has the task: the scheduler gave it, or sent it back to its session.</summary>
    public static readonly IReadOnlyList<string> TakenUp = [Assigned, Continued, ReviewRequested];

    /// <summary>Records something the master did with a task.</summary>
    public static Task AddAsync(IDbTransaction transaction, string taskId, string kind, string? summary, DateTimeOffset at) =>
        InsertAsync(transaction, taskId, Guid.NewGuid().ToString(), kind, summary, at);

    /// <summary>
    /// Records an event, with the id of the message that brought it. Without a <paramref name="text"/> of its own a summary that has to be cut
    /// is kept whole as that.
    /// </summary>
    internal static Task InsertAsync(IDbTransaction transaction, string taskId, string messageId, string kind, string? summary, DateTimeOffset at, string? text = null) =>
        transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO task_events (task_id, message_id, kind, summary, text, occurred_at)
            VALUES (@taskId, @messageId, @kind, @summary, @text, @occurredAt)
            """,
            new
            {
                taskId,
                messageId,
                kind,
                summary = summary is { Length: > MaxSummaryLength } ? summary[..MaxSummaryLength] : summary,
                text = text ?? (summary is { Length: > MaxSummaryLength } ? summary : null),
                occurredAt = at.ToString("O"),
            },
            transaction);
}
