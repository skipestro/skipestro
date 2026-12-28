using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// Deletes a finished task, or a draft of no issue, on a person's request, with its events, sessions, runs, changes and repositories. The tokens it
/// spent stay in <c>message_usage</c>, so what was spent is still known. The draft of an issue goes with the issue.
/// </summary>
/// <remarks>
/// A task that came from an issue is imported again while the issue is open and assigned to the master's user:
/// the row that kept it from being imported twice goes with the task.
/// </remarks>
public sealed class TaskDeletion(SqliteDatabase database, Outbox outbox)
{
    /// <summary>Why a task in another state is not deleted.</summary>
    internal const string WrongState = "Only a task that is done, failed or cancelled can be deleted, or a draft; the draft of an issue goes when the issue is closed or assigned to a person.";

    private static readonly string[] Deletable = [SwarmTaskStatus.Done, SwarmTaskStatus.Failed, SwarmTaskStatus.Cancelled];

    public async Task<ControlOutcome> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<(string Status, string? WorkerId, long? IssueNumber)?>(
            """
            SELECT t.status, w.id, t.issue_number FROM tasks t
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

        if (!Deletable.Contains(task.Value.Status) && task.Value is not { Status: SwarmTaskStatus.Draft, IssueNumber: null })
        {
            return ControlOutcome.WrongState;
        }

        foreach (var table in new[] { "task_events", "task_changes", "task_repositories", "session_runs", "session_reviews", "task_sessions" })
        {
            await connection.ExecuteAsync($"DELETE FROM {table} WHERE task_id = @id", new { id }, transaction);
        }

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
