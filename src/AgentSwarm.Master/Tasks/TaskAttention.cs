using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tasks;

/// <summary>A task that waits for a person, and why.</summary>
public sealed record AttentionItem(string TaskId, string Title, string Status, string Reason, DateTimeOffset UpdatedAt);

/// <summary>A worker offline for long that still holds tasks, which wait for it.</summary>
public sealed record LostWorker(string WorkerId, DateTimeOffset? LastSeenAt, IReadOnlyList<HeldTask> Tasks);

/// <summary>A task a worker holds: one it runs or was given, or one whose working copy and session it keeps.</summary>
public sealed record HeldTask(string Id, string Title, string Status);

/// <summary>
/// Finds what goes nowhere until a person acts: stopped tasks, tasks whose agent asks a person, recently failed ones, queued ones that no online
/// worker can take, because none has their agent ready or serves all of their repositories, and workers offline
/// for long with tasks that wait for them.
/// </summary>
public sealed class TaskAttention(SqliteDatabase database, IOptions<MasterOptions> options, TimeProvider timeProvider)
{
    /// <summary>How long a failed task stays on the list; it stays failed until someone starts it again.</summary>
    public static readonly TimeSpan RecentFailures = TimeSpan.FromDays(7);

    /// <summary>The tasks that wait for a person, the longest waiting first.</summary>
    public async Task<IReadOnlyList<AttentionItem>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var since = (timeProvider.GetUtcNow() - RecentFailures).ToString("O");
        var tasks = await connection.QueryAsync<TaskRow>(
            """
            SELECT id AS Id, title AS Title, status AS Status, error AS Error, agent AS Agent, stop_pending AS StopPending,
                   updated_at AS UpdatedAt
            FROM tasks
            WHERE status IN @waiting OR (status = @failed AND updated_at >= @since)
            ORDER BY updated_at
            """,
            new
            {
                waiting = new[] { SwarmTaskStatus.Stopped, SwarmTaskStatus.Queued },
                failed = SwarmTaskStatus.Failed,
                since,
            });
        var onlineSince = timeProvider.GetUtcNow() - options.Value.WorkerOfflineAfter;
        var workers = (await connection.QueryAsync<(string Id, string Repositories, string Agents, string? LastSeenAt)>(
                "SELECT id, repositories, agents, last_seen_at FROM workers ORDER BY id"))
            .Select(r => new RegisteredWorker(
                r.Id,
                JsonSerializer.Deserialize<List<WorkerAgent>>(r.Agents) ?? [],
                (JsonSerializer.Deserialize<List<string>>(r.Repositories) ?? []).ToHashSet(StringComparer.Ordinal),
                r.LastSeenAt is not null && Parse(r.LastSeenAt) >= onlineSince))
            .ToList();
        var repositories = (await connection.QueryAsync<(string TaskId, string Repository)>(
                """
                SELECT r.task_id, r.repository FROM task_repositories r JOIN tasks t ON t.id = r.task_id
                WHERE t.status = @queued ORDER BY r.path, r.repository
                """,
                new { queued = SwarmTaskStatus.Queued }))
            .ToLookup(r => r.TaskId, r => r.Repository);

        var items = new List<AttentionItem>();
        foreach (var task in tasks)
        {
            var reason = task.Status switch
            {
                SwarmTaskStatus.Stopped when task.StopPending => "Stopping: waits for its worker to end the run.",
                SwarmTaskStatus.Stopped => "Stopped: continue it, queue it again or cancel it.",
                SwarmTaskStatus.Failed => string.IsNullOrWhiteSpace(task.Error) ? "Failed." : task.Error,
                _ => NoWorkerFor(task.Agent ?? options.Value.DefaultAgent, repositories[task.Id].ToList(), workers),
            };
            if (reason is not null)
            {
                items.Add(new AttentionItem(task.Id, task.Title, task.Status, reason, Parse(task.UpdatedAt)));
            }
        }

        return items;
    }

    /// <summary>
    /// The workers offline for longer than <see cref="MasterOptions.WorkerLostAfter"/> that hold tasks, the
    /// longest silent first, each with its tasks.
    /// </summary>
    public async Task<IReadOnlyList<LostWorker>> LostWorkersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string WorkerId, string? LastSeenAt, string TaskId, string Title, string Status)>(
            """
            SELECT w.id, w.last_seen_at, t.id, t.title, t.status
            FROM workers w JOIN tasks t ON t.worker_id = w.id
            WHERE (w.last_seen_at IS NULL OR w.last_seen_at < @lostSince) AND t.status IN @held
            ORDER BY w.last_seen_at, w.id, t.updated_at
            """,
            new
            {
                lostSince = (timeProvider.GetUtcNow() - options.Value.WorkerLostAfter).ToString("O"),
                held = Held,
            });
        return rows
            .GroupBy(r => (r.WorkerId, r.LastSeenAt))
            .Select(g => new LostWorker(
                g.Key.WorkerId,
                g.Key.LastSeenAt is null ? null : Parse(g.Key.LastSeenAt),
                g.Select(r => new HeldTask(r.TaskId, r.Title, r.Status)).ToList()))
            .ToList();
    }

    /// <summary>States in which a task waits for its worker: given or running there, or kept there for later.</summary>
    private static readonly string[] Held =
    [
        SwarmTaskStatus.Assigned, SwarmTaskStatus.Running, SwarmTaskStatus.Stopped, SwarmTaskStatus.InReview,
    ];

    /// <summary>Why no worker can take a queued task with this agent and these repositories, or null if one can.</summary>
    private static string? NoWorkerFor(string agent, List<string> repositories, List<RegisteredWorker> workers)
    {
        if (workers.Count == 0)
        {
            return "Queued: no worker has registered.";
        }

        var ready = workers.Where(w => w.Agents.Any(a => a.Ready && a.Name == agent)).ToList();
        if (ready.Count == 0)
        {
            var problems = workers
                .SelectMany(w => w.Agents.Where(a => a.Name == agent).Select(a => $"{w.Id}: {a.Problem}"))
                .ToList();
            return problems.Count == 0
                ? $"Queued: no worker has the agent {agent}."
                : $"Queued: the agent {agent} is not ready on any worker ({string.Join("; ", problems)}).";
        }

        var capable = ready.Where(w => repositories.All(w.Repositories.Contains)).ToList();
        var names = string.Join(", ", repositories);
        return capable switch
        {
            _ when capable.Any(w => w.Online) => null,
            [] => $"Queued: no worker with the agent {agent} serves {names}.",
            _ => $"Queued: every worker with the agent {agent} that serves {names} is offline.",
        };
    }

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A registered worker with its agents and what it serves.</summary>
    private sealed record RegisteredWorker(string Id, List<WorkerAgent> Agents, HashSet<string> Repositories, bool Online);

    private sealed class TaskRow
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Status { get; init; } = "";
        public string? Error { get; init; }
        public string? Agent { get; init; }
        public bool StopPending { get; init; }
        public string UpdatedAt { get; init; } = "";
    }
}
