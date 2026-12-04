using System.Data;
using AgentSwarm.Contracts;
using Dapper;

namespace AgentSwarm.Worker.Execution;

/// <summary>
/// Applies commands from the master to the worker's database. Runs inside the inbox
/// transaction; the <see cref="TaskExecutor"/> picks the stored tasks up.
/// </summary>
public sealed class WorkerCommandApplier(TimeProvider timeProvider, ILogger<WorkerCommandApplier> logger)
{
    public async Task HandleAsync(Envelope envelope, IDbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(transaction);

        if (envelope.Type != MessageTypes.AssignTask)
        {
            // Cancellation and answers come with later stages.
            logger.LogWarning("Ignoring {Type} for task {TaskId}: not supported yet.", envelope.Type, envelope.CorrelationId);
            return;
        }

        var assign = envelope.PayloadAs<AssignTask>();
        var now = timeProvider.GetUtcNow().ToString("O");
        var inserted = await transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO local_tasks (task_id, repository, title, description, status, session_id, created_at, updated_at)
            VALUES (@TaskId, @Repository, @Title, @Description, @status, @ResumeSessionId, @now, @now)
            ON CONFLICT (task_id) DO NOTHING
            """,
            new { assign.TaskId, assign.Repository, assign.Title, assign.Description, assign.ResumeSessionId, status = LocalTaskStatus.Pending, now },
            transaction);

        if (inserted > 0)
        {
            logger.LogInformation("Accepted task {TaskId}: {Title}", assign.TaskId, assign.Title);
        }
    }
}
