using System.Data;
using Dapper;
using Skipestro.Contracts;
using Skipestro.Master.Forges;
using Skipestro.Messaging;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Tasks;

/// <summary>What became of a request to stop a task or to do something with a stopped one.</summary>
public enum ControlOutcome
{
    Done,
    NotFound,

    /// <summary>The task is not in a state the request applies to.</summary>
    WrongState,

    /// <summary>The task is stopped, but its worker has not yet confirmed that the run ended.</summary>
    StillStopping,

    /// <summary>The request fits the task's state but could not be carried out, for the reason given with it.</summary>
    Refused,
}

/// <summary>
/// Stops tasks on a person's request and takes stopped ones on: continued in their session, queued
/// again or cancelled. Each change and the command it causes are written in one transaction.
/// </summary>
/// <remarks>
/// A task stopped on a worker is Stopped at once, but only the worker's answer (a cancelled result)
/// says the run really ended; until then the task is <em>stopping</em> and nothing is done with it, so
/// that no command overtakes the cancellation on the worker.
/// </remarks>
public sealed class TaskControl(SqliteDatabase database, Outbox outbox, TimeProvider timeProvider)
{
    /// <summary>What a continued session is told.</summary>
    public const string ContinueMessage = "A person stopped this task and now asks you to go on. Carry on with the task from where you left off, commit what you changed, if anything, and stop.";

    private const string SelectTask =
        $"""
        SELECT t.id AS Id, t.status AS Status, t.assignment AS Assignment, s.worker_id AS WorkerId, s.agent_session_id AS SessionId, COALESCE(s.stop_pending, 0) AS StopPending
        FROM tasks t {TaskSessions.JoinOpen} WHERE t.id = @id
        """;

    // Heads a review for a session that starts afresh, since the worker that held the task is gone.
    internal const string ReviewForNewSession =
        "An earlier attempt at this task was reviewed; its work is on the task branches. Address this review:\n\n";

    // Follows the review of a task that changed nothing, as no branch has what the earlier attempt found.
    internal const string ReportForNewSession = "\n\nThe earlier attempt changed nothing. This was its report:\n\n";

    /// <summary>
    /// Stops a queued, assigned or running task. A queued task has no worker and is stopped at once; for
    /// the others the worker is told to cancel the run, which pushes nothing.
    /// </summary>
    public Task<ControlOutcome> StopAsync(string id, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.Queued, SwarmTaskStatus.Assigned, SwarmTaskStatus.Running],
            requireConfirmed: false,
            async (tx, task) =>
            {
                var onWorker = task.WorkerId is not null;
                await SetAsync(tx, id, SwarmTaskStatus.Stopped, stopPending: onWorker);
                await RecordAsync(tx, id, TaskEvents.Stopped, null);
                if (onWorker)
                {
                    await SendAsync(tx, task.WorkerId!, MessageTypes.CancelTask, id, new CancelTask(id));
                }
            },
            cancellationToken);

    /// <summary>
    /// Carries a stopped task on: in its own session on its worker, or, if no session started, queued again.
    /// </summary>
    public Task<ControlOutcome> ContinueAsync(string id, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.Stopped],
            requireConfirmed: true,
            CarryOnAsync,
            cancellationToken);

    /// <summary>
    /// Gives a person's message to the agent of a task: one that is queued has it in its prompt, one at work in the midst of its turn or as the
    /// next, and one that was stopped carries on with it, if <paramref name="resume"/> says that it may.
    /// A task in review is sent back with it instead (<see cref="SendBackAsync"/>).
    /// </summary>
    public Task<ControlOutcome> TellAsync(string id, PersonMessage message, bool resume, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            resume
                ? [SwarmTaskStatus.Queued, SwarmTaskStatus.Assigned, SwarmTaskStatus.Running, SwarmTaskStatus.Stopped]
                : [SwarmTaskStatus.Queued, SwarmTaskStatus.Assigned, SwarmTaskStatus.Running],
            requireConfirmed: true,
            async (tx, task) =>
            {
                if (!await PersonMessages.AddAsync(tx, id, message, withPrompt: false, timeProvider.GetUtcNow()))
                {
                    return;
                }

                if (task.Status == SwarmTaskStatus.Stopped)
                {
                    await CarryOnAsync(tx, task);
                }
                else if (task.WorkerId is not null)
                {
                    await SendAsync(tx, task.WorkerId, MessageTypes.TellAgent, id, new TellAgent(id, message.Id, message.Text, (int)task.Assignment));
                }
            },
            cancellationToken);

    /// <summary>Carries a stopped task on, with what a person wrote and its agent has not read; one that is queued gets it from the scheduler.</summary>
    private async Task CarryOnAsync(IDbTransaction tx, ControlRow task)
    {
        if (task.WorkerId is not null && task.SessionId is not null)
        {
            await SetAsync(tx, task.Id, SwarmTaskStatus.Assigned);
            var unread = await PersonMessages.GiveWithPromptAsync(tx, task.Id);
            await SendAsync(tx, task.WorkerId, MessageTypes.ContinueTask, task.Id, new ContinueTask(task.Id, unread is null ? ContinueMessage : $"{ContinueMessage}\n\n{unread}"));
            await RecordAsync(tx, task.Id, TaskEvents.Continued, $"In its session on {task.WorkerId}.");
        }
        else
        {
            await QueueAsync(tx, task);
            await RecordAsync(tx, task.Id, TaskEvents.Continued, "Queued again: no session had started.");
        }
    }

    /// <summary>Drops the working copy and the session of a stopped task and queues it to be planned anew.</summary>
    public Task<ControlOutcome> RequeueAsync(string id, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.Stopped],
            requireConfirmed: true,
            async (tx, task) =>
            {
                await QueueAsync(tx, task);
                await RecordAsync(tx, id, TaskEvents.Requeued, null);
            },
            cancellationToken);

    /// <summary>Drops the working copy of a stopped task and cancels it; only a person starts it again.</summary>
    public Task<ControlOutcome> CancelAsync(string id, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.Stopped],
            requireConfirmed: true,
            async (tx, task) =>
            {
                await SetAsync(tx, id, SwarmTaskStatus.Cancelled);
                await TaskSessions.EndAsync(tx, id, SwarmTaskStatus.Cancelled, timeProvider.GetUtcNow());
                await ReleaseAsync(tx, task);
                await RecordAsync(tx, id, TaskEvents.Cancelled, "Cancelled by a person.");
            },
            cancellationToken);

    /// <summary>
    /// Sends a task in review back to work: to its session on its worker, or, if the worker is gone, to the queue
    /// with <paramref name="message"/> in the next session's prompt.
    /// </summary>
    /// <param name="id">The task.</param>
    /// <param name="message">What the session is told.</param>
    /// <param name="reviews">The reviews on its pull requests the message holds, or null if it holds none.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="said">What of the message a person wrote, for the conversation to show; null if it is none of theirs.</param>
    public Task<ControlOutcome> SendBackAsync(
        string id,
        string message,
        IReadOnlyList<GivenReview>? reviews,
        CancellationToken cancellationToken,
        PersonMessage? said = null) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.InReview],
            requireConfirmed: false,
            async (tx, task) =>
            {
                if (said is not null && !await PersonMessages.AddAsync(tx, id, said, withPrompt: true, timeProvider.GetUtcNow()))
                {
                    return;
                }

                await RecordAsync(tx, id, TaskEvents.ReviewRequested, message);
                var report = task.WorkerId is null ? await SessionRuns.ReportWithoutChangesAsync(tx, id) : null;
                await tx.Connection!.ExecuteAsync(
                    """
                    UPDATE tasks SET status = @status, pending_message = COALESCE(@pending, pending_message), updated_at = @now
                    WHERE id = @id
                    """,
                    new
                    {
                        status = task.WorkerId is null ? SwarmTaskStatus.Queued : SwarmTaskStatus.Assigned,
                        pending = task.WorkerId is null ? ReviewForNewSession + message + (report is null ? "" : ReportForNewSession + report) : null,
                        now = Now(),
                        id,
                    },
                    tx);

                // Without a worker it is the next session that is given them.
                await SessionReviews.AddAsync(tx, id, task.WorkerId is null ? task.Assignment + 1 : task.Assignment, reviews ?? []);
                if (task.WorkerId is not null)
                {
                    await SendAsync(tx, task.WorkerId, MessageTypes.ContinueTask, id, new ContinueTask(id, message));
                }
            },
            cancellationToken);

    /// <summary>
    /// Ends a task because of its forge: its pull requests were all merged (<see cref="SwarmTaskStatus.Done"/>), or
    /// one was closed, or its issue was closed (<see cref="SwarmTaskStatus.Cancelled"/>).
    /// A task without a running session ends at once and its worker drops the working copy; a running one is stopped
    /// first and ends when its worker confirms the stop (<see cref="ApplyEndAsync"/>), as the first of the forge's
    /// decisions made meanwhile says. A task that has ended is left alone. Repeatable: the forge is checked again
    /// every round while the reason holds.
    /// </summary>
    /// <returns>True if the task ended now, false if it is being stopped or was left alone.</returns>
    public async Task<bool> EndFromForgeAsync(string id, string status, string reason, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<ControlRow>(
            SelectTask,
            new { id },
            transaction);
        if (task is null || task.Status is SwarmTaskStatus.Done or SwarmTaskStatus.Cancelled)
        {
            return false;
        }

        var ended = false;
        if (task.Status is SwarmTaskStatus.Assigned or SwarmTaskStatus.Running)
        {
            await SetAsync(transaction, id, SwarmTaskStatus.Stopped, stopPending: true);
            await RecordAsync(transaction, id, TaskEvents.Stopped, reason);
            await SendAsync(transaction, task.WorkerId!, MessageTypes.CancelTask, id, new CancelTask(id));
            await SetEndAsync(transaction, id, status, reason);
        }
        else if (task.Status == SwarmTaskStatus.Stopped && task.StopPending != 0)
        {
            await SetEndAsync(transaction, id, status, reason);
        }
        else
        {
            await ApplyEndAsync(transaction, id, task.WorkerId, status, reason, outbox, timeProvider);
            ended = true;
        }

        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
        return ended;
    }

    /// <summary>
    /// Ends a task as its forge decided, in the caller's transaction: <paramref name="reason"/> is recorded with the
    /// event and, for a cancelled task, kept as its error; the worker, if any, drops the working copy.
    /// </summary>
    internal static async Task ApplyEndAsync(IDbTransaction tx, string id, string? workerId, string status, string reason, Outbox outbox, TimeProvider timeProvider)
    {
        await tx.Connection!.ExecuteAsync(
            """
            UPDATE tasks SET status = @status, error = @error, end_status = NULL, end_reason = NULL, updated_at = @now
            WHERE id = @id
            """,
            new { status, error = status == SwarmTaskStatus.Cancelled ? reason : null, now = timeProvider.GetUtcNow().ToString("O"), id },
            tx);
        await TaskSessions.EndAsync(tx, id, status, timeProvider.GetUtcNow());
        await TaskEvents.AddAsync(tx, id, status == SwarmTaskStatus.Done ? TaskEvents.Done : TaskEvents.Cancelled, reason, timeProvider.GetUtcNow());
        if (workerId is not null)
        {
            await outbox.EnqueueAsync(tx, Subjects.WorkerCommands(workerId), MessageTypes.ReleaseTask, id, new ReleaseTask(id));
        }
    }

    private static Task<int> SetEndAsync(IDbTransaction tx, string id, string status, string reason) =>
        tx.Connection!.ExecuteAsync(
            "UPDATE tasks SET end_status = @status, end_reason = @reason WHERE id = @id AND end_status IS NULL",
            new { status, reason, id },
            tx);

    private async Task QueueAsync(IDbTransaction tx, ControlRow task)
    {
        // What earlier runs pushed stays on the forge; the new session starts from there.
        await tx.Connection!.ExecuteAsync(
            """
            UPDATE tasks SET status = @queued, error = NULL, end_status = NULL, end_reason = NULL, updated_at = @now
            WHERE id = @Id
            """,
            new { queued = SwarmTaskStatus.Queued, now = Now(), task.Id },
            tx);
        await TaskSessions.EndAsync(tx, task.Id, TaskSessions.Requeued, timeProvider.GetUtcNow());
        await ReleaseAsync(tx, task);
    }

    private async Task ReleaseAsync(IDbTransaction tx, ControlRow task)
    {
        if (task.WorkerId is not null)
        {
            await SendAsync(tx, task.WorkerId, MessageTypes.ReleaseTask, task.Id, new ReleaseTask(task.Id));
        }
    }

    private async Task SetAsync(IDbTransaction tx, string id, string status, bool stopPending = false)
    {
        await tx.Connection!.ExecuteAsync(
            "UPDATE tasks SET status = @status, error = NULL, end_status = NULL, end_reason = NULL, updated_at = @now WHERE id = @id",
            new { status, now = Now(), id },
            tx);
        await TaskSessions.SetStopPendingAsync(tx, id, stopPending);
    }

    private Task RecordAsync(IDbTransaction tx, string id, string kind, string? summary) =>
        TaskEvents.AddAsync(tx, id, kind, summary, timeProvider.GetUtcNow());

    private Task<Envelope> SendAsync<T>(IDbTransaction tx, string workerId, string type, string taskId, T payload) =>
        outbox.EnqueueAsync(tx, Subjects.WorkerCommands(workerId), type, taskId, payload);

    private async Task<ControlOutcome> ControlAsync(
        string id,
        string[] allowed,
        bool requireConfirmed,
        Func<IDbTransaction, ControlRow, Task> change,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<ControlRow>(
            SelectTask,
            new { id },
            transaction);
        if (task is null)
        {
            return ControlOutcome.NotFound;
        }

        if (!allowed.Contains(task.Status))
        {
            return ControlOutcome.WrongState;
        }

        if (requireConfirmed && task.StopPending != 0)
        {
            return ControlOutcome.StillStopping;
        }

        await change(transaction, task);
        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
        return ControlOutcome.Done;
    }

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    private sealed class ControlRow
    {
        public string Id { get; init; } = "";
        public string Status { get; init; } = "";
        public string? WorkerId { get; init; }
        public string? SessionId { get; init; }
        public long Assignment { get; init; }
        public long StopPending { get; init; }
    }
}
