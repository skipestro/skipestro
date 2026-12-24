using System.Data;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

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
    public const string ContinueMessage = "A person stopped this task and now asks you to go on. Carry on with the task from where you left off, commit your work and stop.";

    // Heads a review for a session that starts afresh, since the worker that held the task is gone.
    internal const string ReviewForNewSession =
        "An earlier attempt at this task was reviewed; its work is on the task branches. Address this review:\n\n";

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
            async (tx, task) =>
            {
                if (task.WorkerId is not null && task.SessionId is not null)
                {
                    await SetAsync(tx, id, SwarmTaskStatus.Assigned);
                    await SendAsync(tx, task.WorkerId, MessageTypes.ContinueTask, id, new ContinueTask(id, ContinueMessage));
                    await RecordAsync(tx, id, TaskEvents.Continued, $"In its session on {task.WorkerId}.");
                }
                else
                {
                    await QueueAsync(tx, task);
                    await RecordAsync(tx, id, TaskEvents.Continued, "Queued again: no session had started.");
                }
            },
            cancellationToken);

    /// <summary>
    /// Drops the working copy and the session of a stopped task, or of one whose questions nobody wants to answer,
    /// and queues it to be planned anew.
    /// </summary>
    public Task<ControlOutcome> RequeueAsync(string id, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.Stopped, SwarmTaskStatus.AwaitingAnswer],
            requireConfirmed: true,
            async (tx, task) =>
            {
                await QueueAsync(tx, task);
                await RecordAsync(tx, id, TaskEvents.Requeued, null);
            },
            cancellationToken);

    /// <summary>
    /// Drops the working copy of a stopped task, or of one waiting for answers, and cancels it; only a person starts
    /// it again.
    /// </summary>
    public Task<ControlOutcome> CancelAsync(string id, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.Stopped, SwarmTaskStatus.AwaitingAnswer],
            requireConfirmed: true,
            async (tx, task) =>
            {
                await SetAsync(tx, id, SwarmTaskStatus.Cancelled);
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
    /// <param name="reviewCursor">The last review on the forge the message covers, or null if it covers none.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public Task<ControlOutcome> SendBackAsync(string id, string message, long? reviewCursor, CancellationToken cancellationToken) =>
        ControlAsync(
            id,
            [SwarmTaskStatus.InReview],
            requireConfirmed: false,
            async (tx, task) =>
            {
                await RecordAsync(tx, id, TaskEvents.ReviewRequested, message);
                await tx.Connection!.ExecuteAsync(
                    """
                    UPDATE tasks SET status = @status, pending_message = COALESCE(@pending, pending_message),
                                     review_cursor = COALESCE(@reviewCursor, review_cursor), updated_at = @now
                    WHERE id = @id
                    """,
                    new
                    {
                        status = task.WorkerId is null ? SwarmTaskStatus.Queued : SwarmTaskStatus.Assigned,
                        pending = task.WorkerId is null ? ReviewForNewSession + message : null,
                        reviewCursor,
                        now = Now(),
                        id,
                    },
                    tx);
                if (task.WorkerId is not null)
                {
                    await SendAsync(tx, task.WorkerId, MessageTypes.ContinueTask, id, new ContinueTask(id, message));
                }
            },
            cancellationToken);

    /// <summary>
    /// Ends a task because of its forge: its pull requests were all merged (<see cref="SwarmTaskStatus.Done"/>), or
    /// one was closed, or its issue was closed or taken off the master's user (<see cref="SwarmTaskStatus.Cancelled"/>).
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
            "SELECT id AS Id, status AS Status, worker_id AS WorkerId, session_id AS SessionId, stop_pending AS StopPending FROM tasks WHERE id = @id",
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
            UPDATE tasks SET status = @status, error = @error, stop_pending = 0, end_status = NULL, end_reason = NULL, updated_at = @now
            WHERE id = @id
            """,
            new { status, error = status == SwarmTaskStatus.Cancelled ? reason : null, now = timeProvider.GetUtcNow().ToString("O"), id },
            tx);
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

    /// <summary>True for a stopped task whose worker has not yet confirmed that its run ended.</summary>
    public async Task<bool> IsStoppingAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM tasks WHERE id = @id AND status = @stopped AND stop_pending = 1",
            new { id, stopped = SwarmTaskStatus.Stopped }) > 0;
    }

    private async Task QueueAsync(IDbTransaction tx, ControlRow task)
    {
        // What earlier runs pushed stays on the forge; the new session starts from there.
        await tx.Connection!.ExecuteAsync(
            """
            UPDATE tasks SET status = @queued, worker_id = NULL, session_id = NULL, error = NULL, stop_pending = 0,
                             end_status = NULL, end_reason = NULL, updated_at = @now
            WHERE id = @Id
            """,
            new { queued = SwarmTaskStatus.Queued, now = Now(), task.Id },
            tx);
        await ReleaseAsync(tx, task);
    }

    private async Task ReleaseAsync(IDbTransaction tx, ControlRow task)
    {
        if (task.WorkerId is not null)
        {
            await SendAsync(tx, task.WorkerId, MessageTypes.ReleaseTask, task.Id, new ReleaseTask(task.Id));
        }
    }

    private Task<int> SetAsync(IDbTransaction tx, string id, string status, bool stopPending = false) =>
        tx.Connection!.ExecuteAsync(
            """
            UPDATE tasks SET status = @status, error = NULL, stop_pending = @stopPending, end_status = NULL, end_reason = NULL,
                             updated_at = @now
            WHERE id = @id
            """,
            new { status, stopPending = stopPending ? 1 : 0, now = Now(), id },
            tx);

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
            "SELECT id AS Id, status AS Status, worker_id AS WorkerId, session_id AS SessionId, stop_pending AS StopPending FROM tasks WHERE id = @id",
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
        public long StopPending { get; init; }
    }
}
