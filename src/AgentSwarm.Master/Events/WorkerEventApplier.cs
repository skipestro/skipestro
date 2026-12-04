using System.Data;
using System.Globalization;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using Dapper;

namespace AgentSwarm.Master.Events;

/// <summary>
/// Applies events from workers to the master's task state. Runs inside the inbox transaction.
/// </summary>
public sealed class WorkerEventApplier(TimeProvider timeProvider, ILogger<WorkerEventApplier> logger)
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
        var status = result.Outcome switch
        {
            TaskOutcome.Succeeded => SwarmTaskStatus.InReview,
            TaskOutcome.Cancelled => SwarmTaskStatus.Cancelled,
            _ => SwarmTaskStatus.Failed,
        };

        await InsertEventAsync(envelope, $"Result:{result.Outcome}", result.Error, transaction);
        await transaction.Connection!.ExecuteAsync(
            """
            UPDATE tasks
            SET status = @status, session_id = COALESCE(@SessionId, session_id), branch = @Branch,
                commit_sha = @CommitSha, turns = @Turns, cost_usd = @cost, input_tokens = @InputTokens,
                output_tokens = @OutputTokens, error = @Error, updated_at = @now
            WHERE id = @id
            """,
            new
            {
                status,
                result.SessionId,
                result.Branch,
                result.CommitSha,
                result.Turns,
                cost = result.CostUsd?.ToString(CultureInfo.InvariantCulture),
                result.InputTokens,
                result.OutputTokens,
                result.Error,
                now = Now(),
                id = envelope.CorrelationId,
            },
            transaction);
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
