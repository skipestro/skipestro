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
            "UPDATE tasks SET status = @queued, worker_id = NULL, session_id = NULL, error = NULL, stop_pending = 0, updated_at = @now WHERE id = @Id",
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
            "UPDATE tasks SET status = @status, error = NULL, stop_pending = @stopPending, updated_at = @now WHERE id = @id",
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
