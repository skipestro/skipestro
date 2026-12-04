using System.Data;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Workspaces;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Execution;

/// <summary>
/// Runs pending tasks, up to the worker's slot count at once: prepares the workspace, runs
/// the agent, commits what it left and reports progress and the result through the outbox.
/// A task interrupted by a shutdown is run again on the next start.
/// </summary>
public sealed class TaskExecutor(
    SqliteDatabase database,
    Outbox outbox,
    GitWorkspaceManager workspaces,
    IAgentRuntime runtime,
    IOptions<WorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<TaskExecutor> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>Longest agent text forwarded in one progress event.</summary>
    public const int MaxSummaryLength = 2000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ResumeInterruptedAsync(stoppingToken);

        var running = new Dictionary<string, Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var done in running.Where(r => r.Value.IsCompleted).Select(r => r.Key).ToList())
                {
                    running.Remove(done);
                }

                var free = options.Value.Slots - running.Count;
                if (free > 0)
                {
                    foreach (var task in await NextPendingAsync(running.Keys, free, stoppingToken))
                    {
                        running[task.TaskId] = RunGuardedAsync(task, stoppingToken);
                    }
                }

                await Task.Delay(PollInterval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            await Task.WhenAll(running.Values);
        }
    }

    /// <summary>Runs one task to its end and reports it. Exposed for tests.</summary>
    internal async Task RunAsync(LocalTask task, CancellationToken cancellationToken)
    {
        await InTransactionAsync(tx => SetStatusAndReportAsync(task, LocalTaskStatus.Running, tx, new TaskProgress(task.TaskId, ProgressKind.Started)), cancellationToken);

        Workspace? workspace = null;
        string? sessionId = task.SessionId;
        AgentEvent? final = null;
        try
        {
            workspace = await workspaces.PrepareAsync(task.Repository, task.TaskId, cancellationToken);
            await InTransactionAsync(
                tx => tx.Connection!.ExecuteAsync(
                    "UPDATE local_tasks SET workspace = @Path, branch = @Branch WHERE task_id = @taskId",
                    new { workspace.Path, workspace.Branch, taskId = task.TaskId },
                    tx),
                cancellationToken);

            var request = new AgentRunRequest(Prompt(task), workspace.Path, task.SessionId);
            await foreach (var agentEvent in runtime.RunAsync(request, cancellationToken))
            {
                if (agentEvent.IsFinal)
                {
                    final = agentEvent;
                    sessionId = agentEvent.SessionId ?? sessionId;
                    break;
                }

                if (agentEvent.Type == AgentEvent.SessionStarted)
                {
                    sessionId = agentEvent.SessionId;
                }

                if (ToProgress(task.TaskId, agentEvent) is { } progress)
                {
                    await InTransactionAsync(tx => ReportProgressAsync(task, progress, tx), cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var outcome = final switch
            {
                { Type: AgentEvent.Result, IsError: not true } => TaskOutcome.Succeeded,
                { Type: AgentEvent.Cancelled } => TaskOutcome.Cancelled,
                _ => TaskOutcome.Failed,
            };
            var commit = outcome == TaskOutcome.Succeeded
                ? await workspaces.CommitAllAsync(workspace, $"agent: {task.Title}\n\nTask {task.TaskId}", cancellationToken)
                : null;

            await FinishAsync(
                task,
                new TaskResult(
                    task.TaskId,
                    outcome,
                    workspace.Branch,
                    commit,
                    sessionId,
                    final?.NumTurns,
                    final?.CostUsd,
                    final?.InputTokens,
                    final?.OutputTokens,
                    outcome == TaskOutcome.Succeeded ? null : ErrorOf(final)),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Task {TaskId} interrupted by shutdown; it runs again on the next start.", task.TaskId);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {TaskId} failed.", task.TaskId);
            await FinishAsync(
                task,
                new TaskResult(task.TaskId, TaskOutcome.Failed, workspace?.Branch, SessionId: sessionId, Error: ex.Message),
                CancellationToken.None);
        }
    }

    private async Task RunGuardedAsync(LocalTask task, CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(task, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Left as Running; reset to Pending on the next start.
        }
    }

    private async Task ResumeInterruptedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var count = await connection.ExecuteAsync(
            "UPDATE local_tasks SET status = @pending WHERE status = @running",
            new { pending = LocalTaskStatus.Pending, running = LocalTaskStatus.Running });
        if (count > 0)
        {
            logger.LogInformation("Re-running {Count} task(s) interrupted by the last shutdown.", count);
        }
    }

    private async Task<IReadOnlyList<LocalTask>> NextPendingAsync(
        IEnumerable<string> excluded,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<LocalTask>(
            """
            SELECT task_id AS TaskId, repository AS Repository, title AS Title,
                   description AS Description, session_id AS SessionId
            FROM local_tasks
            WHERE status = @pending AND task_id NOT IN @excluded
            ORDER BY created_at
            LIMIT @limit
            """,
            new { pending = LocalTaskStatus.Pending, excluded = excluded.ToArray(), limit });
        return rows.ToList();
    }

    private Task FinishAsync(LocalTask task, TaskResult result, CancellationToken cancellationToken) =>
        InTransactionAsync(
            async tx =>
            {
                await tx.Connection!.ExecuteAsync(
                    "UPDATE local_tasks SET status = @status, session_id = @sessionId, updated_at = @now WHERE task_id = @taskId",
                    new { status = LocalTaskStatus.Finished, sessionId = result.SessionId, now = Now(), taskId = task.TaskId },
                    tx);
                await outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskResult, task.TaskId, result);
            },
            cancellationToken);

    private async Task SetStatusAndReportAsync(LocalTask task, string status, IDbTransaction tx, TaskProgress progress)
    {
        await tx.Connection!.ExecuteAsync(
            "UPDATE local_tasks SET status = @status, updated_at = @now WHERE task_id = @taskId",
            new { status, now = Now(), taskId = task.TaskId },
            tx);
        await outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskProgress, task.TaskId, progress);
    }

    private async Task ReportProgressAsync(LocalTask task, TaskProgress progress, IDbTransaction tx)
    {
        if (progress.SessionId is not null)
        {
            await tx.Connection!.ExecuteAsync(
                "UPDATE local_tasks SET session_id = @sessionId, updated_at = @now WHERE task_id = @taskId",
                new { sessionId = progress.SessionId, now = Now(), taskId = task.TaskId },
                tx);
        }

        await outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskProgress, task.TaskId, progress);
    }

    private async Task InTransactionAsync(Func<IDbTransaction, Task> work, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await work(transaction);
        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
    }

    private string Subject(LocalTask task) => Subjects.TaskEvents(options.Value.Id, task.TaskId);

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    private static string Prompt(LocalTask task) =>
        string.IsNullOrWhiteSpace(task.Description) ? task.Title : $"{task.Title}\n\n{task.Description}";

    private static TaskProgress? ToProgress(string taskId, AgentEvent agentEvent) => agentEvent.Type switch
    {
        AgentEvent.SessionStarted => new TaskProgress(taskId, ProgressKind.SessionStarted, SessionId: agentEvent.SessionId),
        AgentEvent.AgentMessage => new TaskProgress(taskId, ProgressKind.AgentMessage, Truncate(agentEvent.Text)),
        AgentEvent.ToolUse => new TaskProgress(taskId, ProgressKind.ToolUse, agentEvent.Name),
        _ => null,
    };

    private static string? ErrorOf(AgentEvent? final) => final switch
    {
        null => "The agent ended without a result.",
        { Type: AgentEvent.Error } => final.Message,
        { Type: AgentEvent.Cancelled } => "The session was cancelled.",
        _ => $"The session ended with '{final.Subtype}'.",
    };

    private static string? Truncate(string? text) =>
        text is { Length: > MaxSummaryLength } ? text[..MaxSummaryLength] : text;
}

/// <summary>A task stored on the worker.</summary>
internal sealed class LocalTask
{
    public string TaskId { get; init; } = "";
    public string Repository { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string? SessionId { get; init; }
}
