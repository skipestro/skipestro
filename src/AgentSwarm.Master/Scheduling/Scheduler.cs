using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Scheduling;

/// <summary>
/// Gives queued tasks to registered workers that have the task's repository and a free slot.
/// The status change and the AssignTask command are written in one transaction.
/// </summary>
public sealed class Scheduler(
    SqliteDatabase database,
    Outbox outbox,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<Scheduler> logger)
{
    /// <summary>Assigns as many queued tasks as free slots allow. Returns the number assigned.</summary>
    public async Task<int> AssignQueuedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var workers = (await connection.QueryAsync<WorkerRow>(
            """
            SELECT w.id AS Id, w.repositories AS Repositories,
                   w.slots - (SELECT COUNT(*) FROM tasks t
                              WHERE t.worker_id = w.id AND t.status IN @holding) AS FreeSlots
            FROM workers w
            ORDER BY w.registered_at
            """,
            new { holding = SwarmTaskStatus.HoldingSlot },
            transaction)).ToList();

        var queued = await connection.QueryAsync<QueuedRow>(
            """
            SELECT id AS Id, repository AS Repository, title AS Title, description AS Description,
                   pending_message AS PendingMessage
            FROM tasks WHERE status = @queued ORDER BY created_at
            """,
            new { queued = SwarmTaskStatus.Queued },
            transaction);

        var assigned = 0;
        var catalog = options.Value.Repositories;
        foreach (var task in queued)
        {
            if (!catalog.TryGetValue(task.Repository, out var repository))
            {
                logger.LogWarning("Task {TaskId} waits: repository {Repository} is not in the catalog.", task.Id, task.Repository);
                continue;
            }

            var worker = workers.FirstOrDefault(w => w.FreeSlots > 0 && w.Has(task.Repository));
            if (worker is null)
            {
                continue;
            }

            await connection.ExecuteAsync(
                "UPDATE tasks SET status = @status, worker_id = @workerId, pending_message = NULL, updated_at = @now WHERE id = @id",
                new
                {
                    status = SwarmTaskStatus.Assigned,
                    workerId = worker.Id,
                    now = timeProvider.GetUtcNow().ToString("O"),
                    id = task.Id,
                },
                transaction);
            await outbox.EnqueueAsync(
                transaction,
                Subjects.WorkerCommands(worker.Id),
                MessageTypes.AssignTask,
                task.Id,
                new AssignTask(
                    task.Id,
                    [new TaskRepository(task.Repository, repository.Url, repository.BaseBranch)],
                    task.Title,
                    task.PendingMessage is null
                        ? task.Description
                        : $"{task.Description}\n\nAn earlier attempt at this task was reviewed; its work is on the task branch. Address this review:\n\n{task.PendingMessage}"));

            worker.FreeSlots--;
            assigned++;
        }

        await transaction.CommitAsync(cancellationToken);
        if (assigned > 0)
        {
            outbox.NotifyEnqueued();
        }

        return assigned;
    }

    private sealed class WorkerRow
    {
        public string Id { get; init; } = "";

        public string Repositories { get; init; } = "[]";

        public long FreeSlots { get; set; }

        public bool Has(string repository) =>
            System.Text.Json.JsonSerializer.Deserialize<string[]>(Repositories)?.Contains(repository, StringComparer.Ordinal) == true;
    }

    private sealed class QueuedRow
    {
        public string Id { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";

        /// <summary>Review feedback for a task whose earlier worker is gone, to put in the new session's prompt.</summary>
        public string? PendingMessage { get; init; }
    }
}

/// <summary>Runs the <see cref="Scheduler"/> periodically.</summary>
public sealed class SchedulerService(
    Scheduler scheduler,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<SchedulerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.SchedulerInterval, timeProvider);
        do
        {
            try
            {
                var assigned = await scheduler.AssignQueuedAsync(stoppingToken);
                if (assigned > 0)
                {
                    logger.LogInformation("Assigned {Count} task(s).", assigned);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Scheduling failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
