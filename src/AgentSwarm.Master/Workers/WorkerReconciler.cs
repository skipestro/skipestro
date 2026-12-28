using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Workers;

/// <summary>
/// Compares the tasks a registering worker holds with the master's records of the tasks assigned to it, and
/// settles every difference, recording each action in the task's log. A task the master has assigned to the worker
/// that the worker does not know goes back to the queue (a task in review is only detached from the worker, as
/// when the worker is removed); a task the worker holds that the master no longer has with it, under that number,
/// is cancelled and released there. A task whose <c>AssignTask</c> has not been answered yet is not a difference:
/// the command is still in the worker's queue.
/// </summary>
public sealed class WorkerReconciler(SqliteDatabase database, Outbox outbox, TimeProvider timeProvider, ILogger<WorkerReconciler> logger)
{
    /// <summary>States in which the master expects its worker to hold the task.</summary>
    private static readonly string[] HeldBy =
    [
        SwarmTaskStatus.Assigned, SwarmTaskStatus.Running, SwarmTaskStatus.Stopped, SwarmTaskStatus.InReview,
    ];

    public async Task ReconcileAsync(string workerId, IReadOnlyList<HeldAssignment> held, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);
        var now = timeProvider.GetUtcNow();
        var heldById = held.GroupBy(h => h.TaskId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var records = (await connection.QueryAsync<TaskRecord>(
            $"""
            SELECT t.id AS Id, t.status AS Status, s.worker_id AS WorkerId, t.assignment AS Assignment, t.end_status AS EndStatus, t.end_reason AS EndReason,
                   EXISTS (SELECT 1 FROM task_events e
                           WHERE e.task_id = t.id AND e.kind = @started
                             AND e.id > COALESCE((SELECT MAX(id) FROM task_events WHERE task_id = t.id AND kind = @assigned), 0)) AS Started
            FROM tasks t {TaskSessions.JoinOpen}
            WHERE s.worker_id = @workerId OR t.id IN @ids
            """,
            new { started = TaskEvents.Started, assigned = TaskEvents.Assigned, workerId, ids = heldById.Keys.ToArray() },
            transaction)).ToDictionary(r => r.Id, StringComparer.Ordinal);

        var acted = false;

        // What the master assigned to the worker, which the worker does not hold.
        foreach (var record in records.Values.Where(r => r.WorkerId == workerId && HeldBy.Contains(r.Status) && !heldById.ContainsKey(r.Id)))
        {
            if (record.Status == SwarmTaskStatus.Assigned && !record.Started)
            {
                continue;
            }

            // The task's forge ended it while its session was being stopped: it ends as decided, not queued again.
            if (record.EndStatus is not null && record.EndReason is not null)
            {
                await TaskControl.ApplyEndAsync(transaction, record.Id, null, record.EndStatus, record.EndReason, outbox, timeProvider);
                await Record(transaction, record.Id, $"Worker {workerId} does not know the task; it ends as its forge decided: {record.EndStatus}.", now);
                acted = true;
                continue;
            }

            var inReview = record.Status == SwarmTaskStatus.InReview;
            await connection.ExecuteAsync(
                """
                UPDATE tasks
                SET status = CASE WHEN status = @inReview THEN status ELSE @queued END, updated_at = @now
                WHERE id = @id
                """,
                new { inReview = SwarmTaskStatus.InReview, queued = SwarmTaskStatus.Queued, now = now.ToString("O"), id = record.Id },
                transaction);
            await TaskSessions.EndAsync(transaction, record.Id, TaskSessions.WorkerLostTask, now);
            await Record(
                transaction,
                record.Id,
                inReview
                    ? $"Worker {workerId} does not know the task; it stays in review, without a worker."
                    : $"Worker {workerId} does not know the task; queued again.",
                now);
            acted = true;
        }

        // What the worker holds that the master does not have with it.
        foreach (var task in heldById.Values)
        {
            records.TryGetValue(task.TaskId, out var record);
            var ours = record is not null && record.WorkerId == workerId && HeldBy.Contains(record.Status);
            if (ours && record!.Assignment == task.Assignment)
            {
                continue;
            }

            if (ours && record!.Status == SwarmTaskStatus.Assigned && !record.Started && task.Assignment < record.Assignment)
            {
                // The assignment the worker has not read yet replaces the copy it holds: a pending one at once, a run that is
                // going on once it is stopped.
                continue;
            }

            var reason = record switch
            {
                null => "the master does not know the task",
                { Status: SwarmTaskStatus.Done or SwarmTaskStatus.Cancelled or SwarmTaskStatus.Failed } => $"the task is {record.Status}",
                _ when !ours => record.WorkerId is null ? $"the task is {record.Status}, without a worker" : $"the task is with worker {record.WorkerId}",
                _ => $"the task is assigned as {record.Assignment}, not {task.Assignment}",
            };
            var subject = Subjects.WorkerCommands(workerId);
            // A task that has ended needs no stop: its result would only add a line to its finished log.
            if (record?.Status is not (SwarmTaskStatus.Done or SwarmTaskStatus.Cancelled or SwarmTaskStatus.Failed))
            {
                await outbox.EnqueueAsync(transaction, subject, MessageTypes.CancelTask, task.TaskId, new CancelTask(task.TaskId, task.Assignment));
            }

            await outbox.EnqueueAsync(transaction, subject, MessageTypes.ReleaseTask, task.TaskId, new ReleaseTask(task.TaskId, task.Assignment));
            if (record is not null)
            {
                await Record(transaction, task.TaskId, $"Worker {workerId} holds assignment {task.Assignment}, but {reason}; told to stop it and drop its working copy.", now);
            }
            else
            {
                logger.LogWarning("Worker {WorkerId} holds task {TaskId}, but {Reason}; told to stop it and drop its working copy.", workerId, task.TaskId, reason);
            }

            acted = true;
        }

        await transaction.CommitAsync(cancellationToken);
        if (acted)
        {
            outbox.NotifyEnqueued();
        }
    }

    private Task Record(System.Data.IDbTransaction transaction, string taskId, string summary, DateTimeOffset at)
    {
        logger.LogWarning("Task {TaskId}: {Summary}", taskId, summary);
        return TaskEvents.AddAsync(transaction, taskId, TaskEvents.Reconciled, summary, at);
    }

    private sealed class TaskRecord
    {
        public string Id { get; init; } = "";
        public string Status { get; init; } = "";
        public string? WorkerId { get; init; }
        public int Assignment { get; init; }
        public bool Started { get; init; }
        public string? EndStatus { get; init; }
        public string? EndReason { get; init; }
    }
}
