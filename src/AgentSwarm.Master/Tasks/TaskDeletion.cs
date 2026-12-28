using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// Deletes a finished task or a draft on a person's request, with its events, sessions, runs, changes and repositories. The tokens it
/// spent stay in <c>message_usage</c>, so what was spent is still known. Its issue, if any, is not taken again for the label it may
/// still have, or the task would be back at once.
/// </summary>
public sealed class TaskDeletion(SqliteDatabase database, Outbox outbox)
{
    /// <summary>Why a task in another state is not deleted.</summary>
    internal const string WrongState = "Only a draft or a task that is done, failed or cancelled can be deleted.";

    private static readonly string[] Deletable = [SwarmTaskStatus.Draft, SwarmTaskStatus.Done, SwarmTaskStatus.Failed, SwarmTaskStatus.Cancelled];

    public async Task<ControlOutcome> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<(string Status, string? WorkerId)?>(
            """
            SELECT t.status, w.id FROM tasks t
            LEFT JOIN task_sessions s ON s.task_id = t.id AND s.number = t.assignment
            LEFT JOIN workers w ON w.id = s.worker_id
            WHERE t.id = @id
            """,
            new { id },
            transaction);
        if (task is null)
        {
            return ControlOutcome.NotFound;
        }

        if (!Deletable.Contains(task.Value.Status))
        {
            return ControlOutcome.WrongState;
        }

        foreach (var table in new[] { "task_events", "task_changes", "task_repositories", "session_runs", "session_reviews", "task_sessions" })
        {
            await connection.ExecuteAsync($"DELETE FROM {table} WHERE task_id = @id", new { id }, transaction);
        }

        await connection.ExecuteAsync(
            """
            INSERT INTO dismissed_issues (repository, number)
            SELECT issue_repository, issue_number FROM tasks WHERE id = @id AND issue_number IS NOT NULL
            ON CONFLICT DO NOTHING
            """,
            new { id },
            transaction);
        await connection.ExecuteAsync("DELETE FROM tasks WHERE id = @id", new { id }, transaction);

        // The worker usually dropped the working copy when the task ended; saying so again does no harm.
        if (task.Value.WorkerId is { } workerId)
        {
            await outbox.EnqueueAsync(transaction, Subjects.WorkerCommands(workerId), MessageTypes.ReleaseTask, id, new ReleaseTask(id));
        }

        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
        return ControlOutcome.Done;
    }
}
