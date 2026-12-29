using System.Data;
using Dapper;
using Skipestro.Contracts;
using Skipestro.Master.Tasks;
using Skipestro.Master.Usage;
using Skipestro.Messaging;

namespace Skipestro.Master.Events;

/// <summary>
/// Applies events from workers to the master's task state. Runs inside the inbox transaction. A task
/// that failed or was cancelled on its worker gets its working copy released there, so that nothing of
/// it lingers on the machine and a retry starts from a clean one.
/// </summary>
public sealed class WorkerEventApplier(Outbox outbox, UsagePricing pricing, TimeProvider timeProvider, ILogger<WorkerEventApplier> logger, AgentDrafts? drafts = null)
{
    public async Task HandleAsync(Envelope envelope, IDbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection!;

        // Tokens spent are spent: they count even when the task has since left the worker.
        if (envelope.Type == MessageTypes.TaskUsage)
        {
            await ApplyUsageAsync(envelope, envelope.PayloadAs<TaskUsage>(), transaction);
            return;
        }

        var (owner, assignment) = await connection.QuerySingleOrDefaultAsync<(string? Owner, int Assignment)>(
            $"SELECT s.worker_id, t.assignment FROM tasks t {TaskSessions.JoinOpen} WHERE t.id = @id",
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

        // A run the master has since replaced, even on this same worker, reports nothing.
        var reported = envelope.Type switch
        {
            MessageTypes.TaskProgress => envelope.PayloadAs<TaskProgress>().Assignment,
            MessageTypes.TaskResult => envelope.PayloadAs<TaskResult>().Assignment,
            MessageTypes.MessageRead => envelope.PayloadAs<MessageRead>().Assignment,
            _ => assignment,
        };
        if (reported < assignment)
        {
            logger.LogWarning(
                "Ignoring {Type} from {Sender} for task {TaskId}: assignment {Reported} is older than {Current}.",
                envelope.Type,
                envelope.Sender,
                envelope.CorrelationId,
                reported,
                assignment);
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
            case MessageTypes.MessageRead:
                await PersonMessages.MarkReadAsync(transaction, envelope.CorrelationId, envelope.PayloadAs<MessageRead>().MessageId, envelope.CreatedAt);
                break;
            default:
                logger.LogWarning("Ignoring unknown message type {Type} from {Sender}.", envelope.Type, envelope.Sender);
                break;
        }
    }

    private async Task ApplyProgressAsync(Envelope envelope, TaskProgress progress, IDbTransaction transaction)
    {
        var connection = transaction.Connection!;
        await InsertEventAsync(envelope, progress.Kind.ToString(), progress.Summary ?? progress.SessionId, transaction, progress.Detail);
        if (progress.MessageId is not null)
        {
            drafts?.Finish(envelope.Sender, progress.MessageId);
        }

        if (progress.Kind == ProgressKind.SessionStarted)
        {
            await PersonMessages.MarkPromptReadAsync(transaction, envelope.CorrelationId, envelope.CreatedAt);
        }

        await connection.ExecuteAsync(
            """
            UPDATE tasks
            SET status = CASE WHEN status = @assigned THEN @running ELSE status END,
                updated_at = @now
            WHERE id = @id
            """,
            new
            {
                assigned = SwarmTaskStatus.Assigned,
                running = SwarmTaskStatus.Running,
                now = Now(),
                id = envelope.CorrelationId,
            },
            transaction);
        await TaskSessions.NoteAgentSessionAsync(transaction, envelope.CorrelationId, progress.SessionId);
    }

    private async Task ApplyResultAsync(Envelope envelope, TaskResult result, IDbTransaction transaction)
    {
        var connection = transaction.Connection!;
        var (current, endStatus, endReason) = await connection.QuerySingleAsync<(string Status, string? EndStatus, string? EndReason)>(
            "SELECT status, end_status, end_reason FROM tasks WHERE id = @id",
            new { id = envelope.CorrelationId },
            transaction);
        var changes = result.Changes ?? [];
        var (status, error) = result.Outcome switch
        {
            // Without changes the agent's report is the result, for a person to judge as they would changes.
            TaskOutcome.Succeeded when changes.Count == 0 && string.IsNullOrWhiteSpace(result.Report) =>
                (SwarmTaskStatus.Failed, "The agent finished without changing anything and without a report."),
            TaskOutcome.Succeeded => (SwarmTaskStatus.InReview, result.Error),

            // The worker confirms a stop: the task stays stopped, with its working copy. A cancelled run of a
            // task that is not being stopped is an end; in any other state it is a late echo of a stop.
            TaskOutcome.Cancelled when current == SwarmTaskStatus.Stopped => (SwarmTaskStatus.Stopped, null),
            TaskOutcome.Cancelled when current is SwarmTaskStatus.Assigned or SwarmTaskStatus.Running => (SwarmTaskStatus.Cancelled, result.Error),
            TaskOutcome.Cancelled => (current ?? SwarmTaskStatus.Cancelled, null),
            _ => (SwarmTaskStatus.Failed, result.Error),
        };

        await InsertEventAsync(envelope, TaskEvents.ResultPrefix + result.Outcome, error, transaction);
        if (result.Outcome == TaskOutcome.Cancelled && current is not (SwarmTaskStatus.Stopped or SwarmTaskStatus.Assigned or SwarmTaskStatus.Running))
        {
            return;
        }

        await SessionRuns.AddAsync(transaction, envelope.Sender, result with { TaskId = envelope.CorrelationId }, error ?? result.Error, envelope.CreatedAt);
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

        await connection.ExecuteAsync(
            "UPDATE tasks SET status = @status, error = @error, updated_at = @now WHERE id = @id",
            new { status, error, now = Now(), id = envelope.CorrelationId },
            transaction);
        await TaskSessions.NoteAgentSessionAsync(transaction, envelope.CorrelationId, result.SessionId);
        await TaskSessions.SetStopPendingAsync(transaction, envelope.CorrelationId, pending: false);

        // The task's forge ended it while its session ran: whatever the run's outcome, it ends as decided.
        if (endStatus is not null && endReason is not null)
        {
            await TaskControl.ApplyEndAsync(transaction, envelope.CorrelationId, envelope.Sender, endStatus, endReason, outbox, timeProvider);
            return;
        }

        // Written while the run came to its end: the agent goes on with it, rather than a person judging what does not have it yet.
        if (status == SwarmTaskStatus.InReview && await PersonMessages.GiveWithPromptAsync(transaction, envelope.CorrelationId) is { } unread)
        {
            await connection.ExecuteAsync(
                "UPDATE tasks SET status = @assigned WHERE id = @id",
                new { assigned = SwarmTaskStatus.Assigned, id = envelope.CorrelationId },
                transaction);
            await outbox.EnqueueAsync(transaction, Subjects.WorkerCommands(envelope.Sender), MessageTypes.ContinueTask, envelope.CorrelationId, new ContinueTask(envelope.CorrelationId, unread));
            await TaskEvents.AddAsync(transaction, envelope.CorrelationId, TaskEvents.Continued, "With a message its agent had not read.", timeProvider.GetUtcNow());
        }

        if (status is SwarmTaskStatus.Failed or SwarmTaskStatus.Cancelled)
        {
            await TaskSessions.EndAsync(transaction, envelope.CorrelationId, status, timeProvider.GetUtcNow());
            await outbox.EnqueueAsync(transaction, Subjects.WorkerCommands(envelope.Sender), MessageTypes.ReleaseTask, envelope.CorrelationId, new ReleaseTask(envelope.CorrelationId));
        }
    }

    // The messages of one response repeat its usage, the later ones with the full output, so the larger count of
    // each kind is kept.
    private async Task ApplyUsageAsync(Envelope envelope, TaskUsage usage, IDbTransaction transaction) =>
        await transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO message_usage (task_id, message_id, at, worker_id, model, input_tokens, cache_creation_tokens,
                                       cache_read_tokens, output_tokens, cost_micro_usd)
            SELECT @taskId, @MessageId, @at, @workerId, @Model, @InputTokens, @CacheCreationTokens,
                   @CacheReadTokens, @OutputTokens, @cost
            WHERE EXISTS (SELECT 1 FROM tasks WHERE id = @taskId)
            ON CONFLICT (task_id, message_id) DO UPDATE SET
                input_tokens = MAX(input_tokens, excluded.input_tokens),
                cache_creation_tokens = MAX(cache_creation_tokens, excluded.cache_creation_tokens),
                cache_read_tokens = MAX(cache_read_tokens, excluded.cache_read_tokens),
                output_tokens = MAX(output_tokens, excluded.output_tokens),
                cost_micro_usd = CASE
                    WHEN cost_micro_usd IS NULL OR excluded.cost_micro_usd IS NULL THEN COALESCE(excluded.cost_micro_usd, cost_micro_usd)
                    ELSE MAX(cost_micro_usd, excluded.cost_micro_usd) END
            """,
            new
            {
                taskId = envelope.CorrelationId,
                usage.MessageId,
                at = envelope.CreatedAt.ToUniversalTime().ToString("O"),
                workerId = envelope.Sender,
                usage.Model,
                usage.InputTokens,
                usage.CacheCreationTokens,
                usage.CacheReadTokens,
                usage.OutputTokens,
                cost = pricing.CostMicroUsd(usage),
            },
            transaction);

    private static Task InsertEventAsync(Envelope envelope, string kind, string? summary, IDbTransaction transaction, string? text = null) =>
        TaskEvents.InsertAsync(transaction, envelope.CorrelationId, envelope.MessageId.ToString(), kind, summary, envelope.CreatedAt, text);

    private string Now() => timeProvider.GetUtcNow().ToString("O");
}
