using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Messaging;

namespace Skipestro.Worker.Execution;

/// <summary>
/// Applies commands from the master to the worker's database. Runs inside the inbox
/// transaction; the <see cref="TaskExecutor"/> picks the stored tasks up.
/// </summary>
public sealed class WorkerCommandApplier(Outbox outbox, IOptions<WorkerOptions> options, TimeProvider timeProvider, ILogger<WorkerCommandApplier> logger)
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
            case MessageTypes.TellAgent:
                await TellAsync(envelope.PayloadAs<TellAgent>(), transaction);
                break;
            case MessageTypes.ReleaseTask:
                await ReleaseAsync(envelope.PayloadAs<ReleaseTask>(), transaction);
                break;
            case MessageTypes.CancelTask:
                await CancelAsync(envelope.PayloadAs<CancelTask>(), transaction);
                break;
            default:
                logger.LogWarning("Ignoring {Type} for task {TaskId}: not supported.", envelope.Type, envelope.CorrelationId);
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
            INSERT INTO local_tasks (task_id, repositories, workspace, title, description, status, session_id, agent, model, assignment, created_at, updated_at)
            VALUES (@TaskId, @repositories, @Workspace, @Title, @Description, @pending, @ResumeSessionId, @Agent, @Model, @Assignment, @now, @now)
            ON CONFLICT (task_id) DO UPDATE SET
                repositories = excluded.repositories, workspace = excluded.workspace, title = excluded.title, description = excluded.description,
                status = excluded.status, session_id = excluded.session_id, agent = excluded.agent, model = excluded.model, next_message = NULL,
                assignment = excluded.assignment, release_pending = 0, updated_at = excluded.updated_at
            WHERE local_tasks.status IN (@finished, @releasing)
               OR (local_tasks.status = @pending AND local_tasks.assignment < excluded.assignment)
            """,
            new
            {
                assign.TaskId,
                repositories = JsonSerializer.Serialize(assign.Repositories, ProtocolJson.Options),
                assign.Workspace,
                assign.Title,
                assign.Description,
                assign.ResumeSessionId,
                assign.Agent,
                assign.Model,
                assign.Assignment,
                pending = LocalTaskStatus.Pending,
                finished = LocalTaskStatus.Finished,
                releasing = LocalTaskStatus.Releasing,
                now = Now(),
            },
            transaction);

        if (stored > 0)
        {
            await LocalMessages.DropAsync(transaction, assign.TaskId, before: assign.Assignment);
            logger.LogInformation("Accepted task {TaskId}: {Title}", assign.TaskId, assign.Title);
            return;
        }

        // A run that is going on is stopped for a newer assignment of its task, which starts when the run ends.
        var held = await transaction.Connection!.QuerySingleOrDefaultAsync<StateRow>(
            "SELECT status AS Status, assignment AS Assignment FROM local_tasks WHERE task_id = @TaskId",
            new { assign.TaskId },
            transaction);
        if (held is { Status: LocalTaskStatus.Running or LocalTaskStatus.Stopping } && assign.Assignment > held.Assignment)
        {
            await transaction.Connection!.ExecuteAsync(
                "UPDATE local_tasks SET status = @stopping, replacement = @replacement, next_message = NULL, updated_at = @now WHERE task_id = @TaskId",
                new { assign.TaskId, stopping = LocalTaskStatus.Stopping, replacement = JsonSerializer.Serialize(assign, ProtocolJson.Options), now = Now() },
                transaction);
            logger.LogInformation("Task {TaskId} is assigned again as {Assignment} while assignment {Held} runs; stopping it first.", assign.TaskId, assign.Assignment, held.Assignment);
            return;
        }

        logger.LogWarning(
            "Assignment {Assignment} of task {TaskId} not taken: the worker holds it as {Status} under assignment {Held}.",
            assign.Assignment,
            assign.TaskId,
            held?.Status ?? "nothing",
            held?.Assignment);
    }

    private async Task ContinueAsync(ContinueTask command, IDbTransaction transaction)
    {
        var updated = await transaction.Connection!.ExecuteAsync(
            """
            UPDATE local_tasks
            SET status = @pending, updated_at = @now,
                next_message = CASE WHEN next_message IS NULL THEN @Message ELSE next_message || char(10) || char(10) || @Message END
            WHERE task_id = @TaskId AND status = @finished
            """,
            new { command.TaskId, command.Message, pending = LocalTaskStatus.Pending, finished = LocalTaskStatus.Finished, now = Now() },
            transaction);

        if (updated == 0)
        {
            logger.LogWarning("Cannot continue task {TaskId}: it is not a finished task of this worker.", command.TaskId);
            return;
        }
    }

    /// <summary>
    /// Keeps a message until the agent takes it up. Once the run has ended nothing here would give it to the agent, while the master, which
    /// learns with the result that it was not read, does.
    /// </summary>
    private async Task TellAsync(TellAgent command, IDbTransaction transaction)
    {
        var held = await transaction.Connection!.ExecuteScalarAsync<long>(
            """
            SELECT COUNT(*) FROM local_tasks
            WHERE task_id = @TaskId AND ((status IN (@pending, @running) AND assignment = @Assignment) OR replacement IS NOT NULL)
            """,
            new { command.TaskId, command.Assignment, pending = LocalTaskStatus.Pending, running = LocalTaskStatus.Running },
            transaction);
        if (held == 0)
        {
            logger.LogInformation("A message for task {TaskId} is left to the master: no run of it goes on here.", command.TaskId);
            return;
        }

        await LocalMessages.AddAsync(transaction, command);
    }

    /// <summary>
    /// Drops a task's working copy. A run that has begun is stopped first, and its end releases the copy (the
    /// master asks this when the worker holds a task it has since replaced or lost); a task that has not started is
    /// released at once.
    /// </summary>
    private async Task ReleaseAsync(ReleaseTask command, IDbTransaction transaction)
    {
        var connection = transaction.Connection!;
        if (await IsOtherAssignmentAsync(command.TaskId, command.Assignment, transaction))
        {
            return;
        }

        var updated = await connection.ExecuteAsync(
            "UPDATE local_tasks SET status = @releasing, updated_at = @now WHERE task_id = @TaskId AND status IN (@finished, @pending)",
            new { command.TaskId, releasing = LocalTaskStatus.Releasing, finished = LocalTaskStatus.Finished, pending = LocalTaskStatus.Pending, now = Now() },
            transaction);
        if (updated == 0)
        {
            updated = await connection.ExecuteAsync(
                """
                UPDATE local_tasks
                SET status = @stopping, release_pending = 1, next_message = NULL, updated_at = @now
                WHERE task_id = @TaskId AND status IN (@running, @stopping)
                """,
                new { command.TaskId, stopping = LocalTaskStatus.Stopping, running = LocalTaskStatus.Running, now = Now() },
                transaction);
        }

        if (updated == 0)
        {
            logger.LogWarning("Cannot release task {TaskId}: it is not a task of this worker that can be released.", command.TaskId);
        }
    }

    /// <summary>True for a command that names an assignment other than the one the worker holds the task under.</summary>
    private async Task<bool> IsOtherAssignmentAsync(string taskId, int? assignment, IDbTransaction transaction)
    {
        if (assignment is null)
        {
            return false;
        }

        var held = await transaction.Connection!.ExecuteScalarAsync<int?>(
            "SELECT assignment FROM local_tasks WHERE task_id = @taskId",
            new { taskId },
            transaction);
        if (held is null || held == assignment)
        {
            return false;
        }

        logger.LogWarning("Ignoring a command for assignment {Assignment} of task {TaskId}: the worker holds assignment {Held}.", assignment, taskId, held);
        return true;
    }

    /// <summary>
    /// Stops a task. A run is cancelled by the executor; a task that has not started keeps its working copy
    /// (and a review it was to work in) and is finished. Either way the master is told the task is
    /// cancelled, which tells it that nothing runs any more.
    /// </summary>
    private async Task CancelAsync(CancelTask command, IDbTransaction transaction)
    {
        var connection = transaction.Connection!;
        if (await IsOtherAssignmentAsync(command.TaskId, command.Assignment, transaction))
        {
            return;
        }

        var row = await connection.QuerySingleOrDefaultAsync<StateRow>(
            "SELECT status AS Status, session_id AS SessionId, assignment AS Assignment FROM local_tasks WHERE task_id = @TaskId",
            new { command.TaskId },
            transaction);
        if (row?.Status == LocalTaskStatus.Running)
        {
            // Whatever message the run was started with is spent.
            await connection.ExecuteAsync(
                "UPDATE local_tasks SET status = @stopping, next_message = NULL, updated_at = @now WHERE task_id = @TaskId",
                new { command.TaskId, stopping = LocalTaskStatus.Stopping, now = Now() },
                transaction);
            return;
        }

        if (row?.Status == LocalTaskStatus.Stopping)
        {
            return;
        }

        if (row?.Status == LocalTaskStatus.Pending)
        {
            await connection.ExecuteAsync(
                "UPDATE local_tasks SET status = @finished, updated_at = @now WHERE task_id = @TaskId",
                new { command.TaskId, finished = LocalTaskStatus.Finished, now = Now() },
                transaction);
            await LocalMessages.DropAsync(transaction, command.TaskId);
        }

        await outbox.EnqueueAsync(
            transaction,
            Subjects.TaskEvents(options.Value.Id, command.TaskId),
            MessageTypes.TaskResult,
            command.TaskId,
            new TaskResult(command.TaskId, TaskOutcome.Cancelled, [], row?.SessionId, Error: TaskExecutor.StoppedMessage, Assignment: row?.Assignment ?? command.Assignment ?? 0));
    }

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    private sealed class StateRow
    {
        public string Status { get; init; } = "";
        public string? SessionId { get; init; }
        public int Assignment { get; init; }
    }
}
