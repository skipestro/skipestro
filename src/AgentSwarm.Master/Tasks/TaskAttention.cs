using AgentSwarm.Master.Catalog;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tasks;

/// <summary>A task that waits for a person, and why.</summary>
public sealed record AttentionItem(string TaskId, string Title, string Status, string Reason, DateTimeOffset UpdatedAt);

/// <summary>
/// Finds what goes nowhere until a person acts: stopped tasks, tasks whose agent asks a person, recently failed ones, queued ones that no online
/// worker can take, because none has their agent and components ready or takes tasks on their repository or workspace.
/// </summary>
public sealed class TaskAttention(SqliteDatabase database, ICatalog catalog, IOptions<MasterOptions> options, TimeProvider timeProvider)
{
    /// <summary>How long a failed task stays on the list; it stays failed until someone starts it again.</summary>
    public static readonly TimeSpan RecentFailures = TimeSpan.FromDays(7);

    /// <summary>The tasks that wait for a person, the longest waiting first.</summary>
    public async Task<IReadOnlyList<AttentionItem>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var since = (timeProvider.GetUtcNow() - RecentFailures).ToString("O");
        var tasks = await connection.QueryAsync<TaskRow>(
            $"""
            SELECT t.id AS Id, t.title AS Title, t.status AS Status, t.error AS Error, t.agent AS Agent, t.repository AS Repository, t.workspace AS Workspace, t.requires AS Requires,
                   COALESCE(s.stop_pending, 0) AS StopPending, t.updated_at AS UpdatedAt
            FROM tasks t {TaskSessions.JoinOpen}
            WHERE t.status IN @waiting OR (t.status = @failed AND t.updated_at >= @since)
            ORDER BY t.updated_at
            """,
            new
            {
                waiting = new[] { SwarmTaskStatus.Stopped, SwarmTaskStatus.Queued },
                failed = SwarmTaskStatus.Failed,
                since,
            });
        var onlineSince = timeProvider.GetUtcNow() - options.Value.WorkerOfflineAfter;
        var workers = (await connection.QueryAsync<(string Id, string Repositories, string Workspaces, string Components, string? LastSeenAt)>(
                "SELECT id, repositories, workspaces, components, last_seen_at FROM workers ORDER BY id"))
            .Select(r => new RegisteredWorker(
                r.Id,
                new WorkerOffer(r.Repositories, r.Workspaces, r.Components),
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
                _ => NoWorkerFor(task.Agent ?? options.Value.DefaultAgent, task, catalog.Current.RequiredComponents(task.Workspace, repositories[task.Id], TaskRequirements.FromJson(task.Requires)), workers),
            };
            if (reason is not null)
            {
                items.Add(new AttentionItem(task.Id, task.Title, task.Status, reason, Parse(task.UpdatedAt)));
            }
        }

        return items;
    }

    /// <summary>Why no worker can take a queued task with this agent and these components, or null if one can.</summary>
    private static string? NoWorkerFor(string agent, TaskRow task, IReadOnlyList<string> needed, List<RegisteredWorker> workers)
    {
        if (workers.Count == 0)
        {
            return "Queued: no worker has registered.";
        }

        var ready = workers.Where(w => w.Offer.Runs(agent)).ToList();
        if (ready.Count == 0)
        {
            var problems = workers
                .Where(w => w.Offer.Agent(agent) is not null)
                .Select(w => $"{w.Id}: {w.Offer.Agent(agent)!.Problem}")
                .ToList();
            return problems.Count == 0
                ? $"Queued: no worker has the agent {agent}."
                : $"Queued: the agent {agent} is not ready on any worker ({string.Join("; ", problems)}).";
        }

        var serving = ready.Where(w => w.Offer.Serves(task.Repository, task.Workspace)).ToList();
        var names = task.Workspace is null ? task.Repository : $"the workspace {task.Workspace}";
        if (serving.Count == 0)
        {
            return $"Queued: no worker with the agent {agent} serves {names}.";
        }

        var equipped = serving.Where(w => w.Offer.Lacks(needed).Count == 0).ToList();
        if (equipped.Count == 0)
        {
            var lacking = serving.Select(w => $"{w.Id}: {string.Join(", ", w.Offer.Lacks(needed))}");
            return $"Queued: no worker with the agent {agent} that serves {names} has the components it needs ({string.Join("; ", lacking)}).";
        }

        var having = needed.Count == 0 ? "" : $" and has {string.Join(", ", needed)}";
        return equipped.Any(w => w.Online) ? null : $"Queued: every worker with the agent {agent} that serves {names}{having} is offline.";
    }

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    private sealed record RegisteredWorker(string Id, WorkerOffer Offer, bool Online);

    private sealed class TaskRow
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Status { get; init; } = "";
        public string? Error { get; init; }
        public string? Agent { get; init; }
        public string Repository { get; init; } = "";
        public string? Workspace { get; init; }
        public string? Requires { get; init; }
        public bool StopPending { get; init; }
        public string UpdatedAt { get; init; } = "";
    }
}
