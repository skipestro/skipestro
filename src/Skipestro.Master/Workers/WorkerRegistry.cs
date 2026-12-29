using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Master.Tasks;
using Skipestro.Master.Updates;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Workers;

/// <summary>Accepts or refuses workers and records the accepted ones.</summary>
public sealed class WorkerRegistry(SqliteDatabase database, IOptions<MasterOptions> options, TimeProvider timeProvider)
{
    public async Task<RegisterReply> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Judge(request.WorkerId, request.ProtocolVersion) is { Accepted: false } refusal)
        {
            return refusal;
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO workers (id, protocol_version, repositories, workspaces, components, version, registered_at, last_seen_at)
            VALUES (@WorkerId, @ProtocolVersion, @repositories, @workspaces, @components, @Version, @now, @now)
            ON CONFLICT (id) DO UPDATE SET
                protocol_version = excluded.protocol_version,
                repositories = excluded.repositories,
                workspaces = excluded.workspaces,
                components = excluded.components,
                version = excluded.version,
                last_seen_at = excluded.last_seen_at
            """,
            new
            {
                request.WorkerId,
                request.ProtocolVersion,
                request.Version,
                repositories = JsonSerializer.Serialize(request.Repositories),
                workspaces = JsonSerializer.Serialize(request.Workspaces ?? []),
                components = JsonSerializer.Serialize(request.Components),
                now = timeProvider.GetUtcNow().ToString("O"),
            },
            transaction);

        // Workers share icons, so one must not be able to change what another's component looks like.
        var icons = (request.Icons ?? new Dictionary<string, string>())
            .Where(i => ComponentIcon.Problem(i.Value) is null && ComponentIcon.Hash(i.Value) == i.Key)
            .Select(i => new { Hash = i.Key, Svg = i.Value });
        await connection.ExecuteAsync("INSERT OR IGNORE INTO component_icons (hash, svg) VALUES (@Hash, @Svg)", icons, transaction);
        await DropUnusedIconsAsync(connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return new RegisterReply(true);
    }

    /// <summary>The SVG of a component's icon, by the hash the component names it by; null if there is none.</summary>
    public async Task<string?> FindIconAsync(string hash, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<string>("SELECT svg FROM component_icons WHERE hash = @hash", new { hash });
    }

    private static Task<int> DropUnusedIconsAsync(DbConnection connection, DbTransaction transaction) =>
        connection.ExecuteAsync(
            """
            DELETE FROM component_icons WHERE NOT EXISTS (
                SELECT 1 FROM workers w, json_each(w.components) c WHERE json_extract(c.value, '$.Icon') = component_icons.hash)
            """,
            transaction: transaction);

    /// <summary>Whether a worker would be taken in; writes nothing.</summary>
    public static RegisterReply Judge(string workerId, int protocolVersion) =>
        protocolVersion != Protocol.Version
            ? new RegisterReply(false, $"Protocol version {protocolVersion} is not supported; the master speaks {Protocol.Version}.")
            : !Subjects.IsValidToken(workerId)
            ? new RegisterReply(false, $"Worker id '{workerId}' may contain only letters, digits, '-' and '_'.")
            : new RegisterReply(true);

    /// <summary>
    /// Notes that a worker is alive. A worker the master does not know, such as one taken out of the swarm, is
    /// not registered by it; returns false for one.
    /// </summary>
    public async Task<bool> RecordHeartbeatAsync(string workerId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(
            "UPDATE workers SET last_seen_at = @now WHERE id = @workerId",
            new { workerId, now = timeProvider.GetUtcNow().ToString("O") }) > 0;
    }

    /// <summary>
    /// Takes a worker out of the swarm. Its running tasks are queued again for another worker, which
    /// starts a new session from the pushed branches; its tasks in review stay there without a worker,
    /// so a review asking for changes queues them too. Returns false if the worker is unknown.
    /// </summary>
    public async Task<bool> RemoveAsync(string workerId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var left = (await connection.QueryAsync<string>(
            "SELECT task_id FROM task_sessions WHERE worker_id = @workerId AND ended_at IS NULL",
            new { workerId },
            transaction)).ToList();
        foreach (var task in left)
        {
            await connection.ExecuteAsync(
                "UPDATE tasks SET status = CASE WHEN status IN @holding THEN @queued ELSE status END, updated_at = @now WHERE id = @task",
                new { holding = SwarmTaskStatus.OccupyingWorker, queued = SwarmTaskStatus.Queued, task, now = now.ToString("O") },
                transaction);
            await TaskSessions.EndAsync(transaction, task, TaskSessions.WorkerRemoved, now);
        }

        await connection.ExecuteAsync("DELETE FROM worker_updates WHERE worker_id = @workerId", new { workerId }, transaction);
        var removed = await connection.ExecuteAsync("DELETE FROM workers WHERE id = @workerId", new { workerId }, transaction);
        await DropUnusedIconsAsync(connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return removed > 0;
    }

    /// <summary>
    /// The registered workers, by id, each with the task it runs, that task's latest event and the tasks it still
    /// holds the working copies of.
    /// </summary>
    public async Task<IReadOnlyList<WorkerView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<WorkerRow>(
            """
            SELECT w.id AS Id, w.repositories AS Repositories, w.workspaces AS Workspaces, w.components AS Components, w.registered_at AS RegisteredAt,
                   w.last_seen_at AS LastSeenAt, w.version AS Version,
                   u.version AS UpdateVersion, u.state AS UpdateState, u.forced AS UpdateForced, u.switched AS UpdateSwitched,
                   u.error AS UpdateError,
                   t.id AS TaskId, t.title AS TaskTitle, t.status AS TaskStatus,
                   (SELECT occurred_at FROM task_events
                    WHERE task_id = t.id AND kind IN @takenUp ORDER BY id DESC LIMIT 1) AS TaskTakenAt,
                   e.id AS EventId, e.kind AS EventKind, e.summary AS EventSummary, e.occurred_at AS EventAt,
                   (SELECT COUNT(*) FROM tasks t2 JOIN task_sessions s ON s.task_id = t2.id AND s.ended_at IS NULL WHERE s.worker_id = w.id AND t2.status = @inReview) AS InReview,
                   (SELECT COUNT(*) FROM tasks t2 JOIN task_sessions s ON s.task_id = t2.id AND s.ended_at IS NULL WHERE s.worker_id = w.id AND t2.status = @stopped) AS Stopped
            FROM workers w
            LEFT JOIN worker_updates u ON u.worker_id = w.id
            LEFT JOIN tasks t ON t.id = (SELECT t2.id FROM tasks t2 JOIN task_sessions s ON s.task_id = t2.id AND s.ended_at IS NULL
                                         WHERE s.worker_id = w.id AND t2.status IN @occupying
                                         ORDER BY t2.updated_at DESC LIMIT 1)
            LEFT JOIN task_events e ON e.id = (SELECT MAX(id) FROM task_events WHERE task_id = t.id AND kind <> 'PersonMessage')
            ORDER BY w.id
            """,
            new
            {
                occupying = SwarmTaskStatus.OccupyingWorker,
                takenUp = TaskEvents.TakenUp,
                inReview = SwarmTaskStatus.InReview,
                stopped = SwarmTaskStatus.Stopped,
            });
        var onlineSince = timeProvider.GetUtcNow() - options.Value.WorkerOfflineAfter;
        return rows
            .Select(r => new WorkerView(
                r.Id,
                JsonSerializer.Deserialize<List<string>>(r.Repositories) ?? [],
                JsonSerializer.Deserialize<List<string>>(r.Workspaces) ?? [],
                JsonSerializer.Deserialize<List<WorkerComponent>>(r.Components) ?? [],
                Parse(r.RegisteredAt),
                r.TaskId is null
                    ? null
                    : new WorkerTaskView(
                        r.TaskId,
                        r.TaskTitle ?? "",
                        r.TaskStatus ?? "",
                        r.TaskTakenAt is null ? null : Parse(r.TaskTakenAt),
                        r.EventId is null ? null : new TaskEventView(r.EventId.Value, r.EventKind ?? "", r.EventSummary, Parse(r.EventAt!))),
                (int)r.InReview,
                (int)r.Stopped,
                r.LastSeenAt is null ? null : Parse(r.LastSeenAt),
                r.LastSeenAt is not null && Parse(r.LastSeenAt) >= onlineSince,
                r.Version,
                r.UpdateVersion is null ? null : new WorkerUpdateView(
                    r.UpdateVersion, Enum.Parse<UpdateState>(r.UpdateState!), r.UpdateForced == 1, r.UpdateSwitched == 1, r.UpdateError)))
            .ToList();
    }

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    private sealed class WorkerRow
    {
        public string Id { get; init; } = "";
        public string Repositories { get; init; } = "";
        public string Workspaces { get; init; } = "[]";
        public string Components { get; init; } = "[]";
        public string RegisteredAt { get; init; } = "";
        public string? LastSeenAt { get; init; }
        public string? Version { get; init; }
        public string? UpdateVersion { get; init; }
        public string? UpdateState { get; init; }
        public long? UpdateForced { get; init; }
        public long? UpdateSwitched { get; init; }
        public string? UpdateError { get; init; }
        public string? TaskId { get; init; }
        public string? TaskTitle { get; init; }
        public string? TaskStatus { get; init; }
        public string? TaskTakenAt { get; init; }
        public long? EventId { get; init; }
        public string? EventKind { get; init; }
        public string? EventSummary { get; init; }
        public string? EventAt { get; init; }
        public long InReview { get; init; }
        public long Stopped { get; init; }
    }
}

/// <summary>What a worker is doing, as a list of workers shows it.</summary>
public enum WorkerState
{
    /// <summary>No task, and ready for one.</summary>
    Idle,

    /// <summary>Given a task whose session has not started yet.</summary>
    Starting,

    /// <summary>Running a task.</summary>
    Busy,

    /// <summary>No task and no agent that could run one, so it gets none.</summary>
    NoAgent,
}

/// <summary>
/// A registered worker with what it takes tasks on, repositories alone and workspaces, and the task it runs, if any; one without an agent that is ready is
/// given no tasks. Its tasks in review or stopped are not running but keep their working copies, and their
/// sessions, on it. It is online while its heartbeats come; one that stopped sending them may be down or cut off
/// from NATS, and keeps its tasks all the same. Its version is that of the build it registered with; none for a worker
/// that registered before workers reported one. Once it is to change to another version that is ready, it is given no tasks.
/// </summary>
public sealed record WorkerView(
    string Id,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Workspaces,
    IReadOnlyList<WorkerComponent> Components,
    DateTimeOffset RegisteredAt,
    WorkerTaskView? CurrentTask,
    int TasksInReview,
    int TasksStopped,
    DateTimeOffset? LastSeenAt,
    bool Online,
    string? Version = null,
    WorkerUpdateView? Update = null)
{
    public WorkerState State => CurrentTask?.Status switch
    {
        SwarmTaskStatus.Running => WorkerState.Busy,
        SwarmTaskStatus.Assigned => WorkerState.Starting,
        _ when !Components.Any(c => c.Ready && c.Kind == WorkerComponent.AgentKind) => WorkerState.NoAgent,
        _ => WorkerState.Idle,
    };
}

/// <summary>
/// The task a worker is given or runs: when the worker got it (for this run), and its latest event.
/// </summary>
public sealed record WorkerTaskView(string Id, string Title, string Status, DateTimeOffset? TakenAt, TaskEventView? LastEvent);
