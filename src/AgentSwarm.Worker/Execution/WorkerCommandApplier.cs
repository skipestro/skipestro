using System.Data;
using System.Text.Json;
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

        switch (envelope.Type)
        {
            case MessageTypes.AssignTask:
                await AssignAsync(envelope.PayloadAs<AssignTask>(), transaction);
                break;
            case MessageTypes.ContinueTask:
                await ContinueAsync(envelope.PayloadAs<ContinueTask>(), transaction);
                break;
            case MessageTypes.ReleaseTask:
                await ReleaseAsync(envelope.PayloadAs<ReleaseTask>(), transaction);
                break;
            default:
                // Cancellation and answers come with later stages.
                logger.LogWarning("Ignoring {Type} for task {TaskId}: not supported yet.", envelope.Type, envelope.CorrelationId);
                break;
        }
    }

    private async Task AssignAsync(AssignTask assign, IDbTransaction transaction)
    {
        // A task assigned again after it finished here (re-planned back to this worker, or started again
        // after a failure) starts over, even while its working copy is being released: the executor
        // releases before it picks pending tasks up, so the task then gets a fresh one. A task that is
        // still pending or running keeps going.
        var stored = await transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO local_tasks (task_id, repositories, title, description, status, session_id, model, created_at, updated_at)
            VALUES (@TaskId, @repositories, @Title, @Description, @pending, @ResumeSessionId, @Model, @now, @now)
            ON CONFLICT (task_id) DO UPDATE SET
                repositories = excluded.repositories, title = excluded.title, description = excluded.description,
                status = excluded.status, session_id = excluded.session_id, model = excluded.model, next_message = NULL,
                updated_at = excluded.updated_at
            WHERE local_tasks.status IN (@finished, @releasing)
            """,
            new
            {
                assign.TaskId,
                repositories = JsonSerializer.Serialize(assign.Repositories, ProtocolJson.Options),
                assign.Title,
                assign.Description,
                assign.ResumeSessionId,
                assign.Model,
                pending = LocalTaskStatus.Pending,
                finished = LocalTaskStatus.Finished,
                releasing = LocalTaskStatus.Releasing,
                now = Now(),
            },
            transaction);

        if (stored > 0)
        {
            logger.LogInformation("Accepted task {TaskId}: {Title}", assign.TaskId, assign.Title);
        }
    }

    private async Task ContinueAsync(ContinueTask command, IDbTransaction transaction)
    {
        var updated = await transaction.Connection!.ExecuteAsync(
            """
            UPDATE local_tasks SET status = @pending, next_message = @Message, updated_at = @now
            WHERE task_id = @TaskId AND status = @finished
            """,
            new { command.TaskId, command.Message, pending = LocalTaskStatus.Pending, finished = LocalTaskStatus.Finished, now = Now() },
            transaction);

        if (updated == 0)
        {
            logger.LogWarning("Cannot continue task {TaskId}: it is not a finished task of this worker.", command.TaskId);
        }
    }

    private async Task ReleaseAsync(ReleaseTask command, IDbTransaction transaction)
    {
        var updated = await transaction.Connection!.ExecuteAsync(
            "UPDATE local_tasks SET status = @releasing, updated_at = @now WHERE task_id = @TaskId AND status = @finished",
            new { command.TaskId, releasing = LocalTaskStatus.Releasing, finished = LocalTaskStatus.Finished, now = Now() },
            transaction);

        if (updated == 0)
        {
            logger.LogWarning("Cannot release task {TaskId}: it is not a finished task of this worker.", command.TaskId);
        }
    }

    private string Now() => timeProvider.GetUtcNow().ToString("O");
}
