using System.Data;
using System.Globalization;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging;
using Dapper;

namespace AgentSwarm.Master.Events;

/// <summary>
/// Applies events from workers to the master's task state. Runs inside the inbox transaction. A task
/// that failed or was cancelled on its worker gets its working copy released there, so that nothing of
/// it lingers on the machine and a retry starts from a clean one.
/// </summary>
public sealed class WorkerEventApplier(Outbox outbox, TimeProvider timeProvider, ILogger<WorkerEventApplier> logger)
{
    /// <summary>Longest summary stored per event; agent messages can be long.</summary>
    public const int MaxSummaryLength = 2000;

    public async Task HandleAsync(Envelope envelope, IDbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection!;

        var owner = await connection.ExecuteScalarAsync<string?>(
            "SELECT worker_id FROM tasks WHERE id = @id",
            new { id = envelope.CorrelationId },
            transaction);
        if (owner is null || !string.Equals(owner, envelope.Sender, StringComparison.Ordinal))
        {
            // A worker reports only on tasks assigned to it; anything else is dropped as handled.
            logger.LogWarning(
                "Ignoring {Type} from {Sender} for task {TaskId} assigned to {Owner}.",
                envelope.Type,
                envelope.Sender,
                envelope.CorrelationId,
                owner ?? "nobody");
            return;
        }

        switch (envelope.Type)
        {
            case MessageTypes.TaskProgress:
                await ApplyProgressAsync(envelope, envelope.PayloadAs<TaskProgress>(), transaction);
                break;
            case MessageTypes.TaskResult:
                await ApplyResultAsync(envelope, envelope.PayloadAs<TaskResult>(), transaction);
                break;
            default:
                logger.LogWarning("Ignoring unknown message type {Type} from {Sender}.", envelope.Type, envelope.Sender);
                break;
        }
    }

    private async Task ApplyProgressAsync(Envelope envelope, TaskProgress progress, IDbTransaction transaction)
    {
        var connection = transaction.Connection!;
        await InsertEventAsync(envelope, progress.Kind.ToString(), progress.Summary ?? progress.SessionId, transaction);

        await connection.ExecuteAsync(
            """
            UPDATE tasks
            SET status = CASE WHEN status = @assigned THEN @running ELSE status END,
                session_id = COALESCE(@sessionId, session_id),
                updated_at = @now
            WHERE id = @id
            """,
            new
            {
                assigned = SwarmTaskStatus.Assigned,
                running = SwarmTaskStatus.Running,
                sessionId = progress.SessionId,
                now = Now(),
                id = envelope.CorrelationId,
            },
            transaction);
    }

    private async Task ApplyResultAsync(Envelope envelope, TaskResult result, IDbTransaction transaction)
    {
        var connection = transaction.Connection!;
        var current = await connection.ExecuteScalarAsync<string>("SELECT status FROM tasks WHERE id = @id", new { id = envelope.CorrelationId }, transaction);
        var changes = result.Changes ?? [];
        var (status, error) = result.Outcome switch
        {
            TaskOutcome.Succeeded when changes.Count == 0 => (SwarmTaskStatus.Failed, "The agent finished without changing anything."),
            TaskOutcome.Succeeded => (SwarmTaskStatus.InReview, result.Error),

            // The worker confirms a stop: the task stays stopped, with its working copy. A cancelled run of a
            // task that is not being stopped is an end; in any other state it is a late echo of a stop.
            TaskOutcome.Cancelled when current == SwarmTaskStatus.Stopped => (SwarmTaskStatus.Stopped, null),
            TaskOutcome.Cancelled when current is SwarmTaskStatus.Assigned or SwarmTaskStatus.Running => (SwarmTaskStatus.Cancelled, result.Error),
            TaskOutcome.Cancelled => (current ?? SwarmTaskStatus.Cancelled, null),
            _ => (SwarmTaskStatus.Failed, result.Error),
        };

        await InsertEventAsync(envelope, $"Result:{result.Outcome}", error, transaction);
        if (result.Outcome == TaskOutcome.Cancelled && current is not (SwarmTaskStatus.Stopped or SwarmTaskStatus.Assigned or SwarmTaskStatus.Running))
        {
            return;
        }

        foreach (var change in changes)
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO task_changes (task_id, repository, branch, commit_sha, updated_at)
                VALUES (@taskId, @Repository, @Branch, @CommitSha, @now)
                ON CONFLICT (task_id, repository) DO UPDATE SET
                    branch = excluded.branch, commit_sha = excluded.commit_sha, updated_at = excluded.updated_at
                """,
                new { taskId = envelope.CorrelationId, change.Repository, change.Branch, change.CommitSha, now = Now() },
                transaction);
        }

        // Counters add up over the runs of a task: a continued session reports only its own run.
        await connection.ExecuteAsync(
            """
            UPDATE tasks
            SET status = @status, session_id = COALESCE(@SessionId, session_id),
                turns = COALESCE(turns, 0) + COALESCE(@Turns, 0),
                cost_usd = @cost,
                input_tokens = COALESCE(input_tokens, 0) + COALESCE(@InputTokens, 0),
                output_tokens = COALESCE(output_tokens, 0) + COALESCE(@OutputTokens, 0),
                error = @error, stop_pending = 0, updated_at = @now
            WHERE id = @id
            """,
            new
            {
                status,
                result.SessionId,
                result.Turns,
                cost = await TotalCostAsync(envelope.CorrelationId, result.CostUsd, transaction),
                result.InputTokens,
                result.OutputTokens,
                error,
                now = Now(),
                id = envelope.CorrelationId,
            },
            transaction);

        if (status is SwarmTaskStatus.Failed or SwarmTaskStatus.Cancelled)
        {
            await outbox.EnqueueAsync(transaction, Subjects.WorkerCommands(envelope.Sender), MessageTypes.ReleaseTask, envelope.CorrelationId, new ReleaseTask(envelope.CorrelationId));
        }
    }

    // Cost is stored as text to keep the decimal exact, so it is summed here rather than in SQL.
    private static async Task<string?> TotalCostAsync(string taskId, decimal? cost, IDbTransaction transaction)
    {
        var stored = await transaction.Connection!.ExecuteScalarAsync<string?>(
            "SELECT cost_usd FROM tasks WHERE id = @taskId",
            new { taskId },
            transaction);
        var total = (stored is null ? 0m : decimal.Parse(stored, CultureInfo.InvariantCulture)) + (cost ?? 0m);
        return stored is null && cost is null ? null : total.ToString(CultureInfo.InvariantCulture);
    }

    private static Task<int> InsertEventAsync(Envelope envelope, string kind, string? summary, IDbTransaction transaction) =>
        transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO task_events (task_id, message_id, kind, summary, occurred_at)
            VALUES (@taskId, @messageId, @kind, @summary, @occurredAt)
            """,
            new
            {
                taskId = envelope.CorrelationId,
                messageId = envelope.MessageId.ToString(),
                kind,
                summary = summary is { Length: > MaxSummaryLength } ? summary[..MaxSummaryLength] : summary,
                occurredAt = envelope.CreatedAt.ToString("O"),
            },
            transaction);

    private string Now() => timeProvider.GetUtcNow().ToString("O");
}
