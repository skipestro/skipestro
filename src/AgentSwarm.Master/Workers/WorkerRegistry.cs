using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Master.Tasks;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Workers;

/// <summary>Accepts or refuses workers and records the accepted ones.</summary>
public sealed class WorkerRegistry(SqliteDatabase database, IOptions<MasterOptions> options, TimeProvider timeProvider)
{
    public async Task<RegisterReply> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ProtocolVersion != Protocol.Version)
        {
            return new RegisterReply(false, $"Protocol version {request.ProtocolVersion} is not supported; the master speaks {Protocol.Version}.");
        }

        if (!Subjects.IsValidToken(request.WorkerId))
        {
            return new RegisterReply(false, $"Worker id '{request.WorkerId}' may contain only letters, digits, '-' and '_'.");
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO workers (id, protocol_version, repositories, agent_auth, version, registered_at, last_seen_at)
            VALUES (@WorkerId, @ProtocolVersion, @repositories, @agentAuth, @Version, @now, @now)
            ON CONFLICT (id) DO UPDATE SET
                protocol_version = excluded.protocol_version,
                repositories = excluded.repositories,
                agent_auth = excluded.agent_auth,
                version = excluded.version,
                last_seen_at = excluded.last_seen_at
            """,
            new
            {
                request.WorkerId,
                request.ProtocolVersion,
                request.Version,
                repositories = JsonSerializer.Serialize(request.Repositories),
                agentAuth = request.AgentAuth.ToString(),
                now = timeProvider.GetUtcNow().ToString("O"),
            });

        return new RegisterReply(true);
    }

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
        var now = timeProvider.GetUtcNow().ToString("O");
        await connection.ExecuteAsync(
            """
            UPDATE tasks
            SET status = CASE WHEN status IN @holding THEN @queued ELSE status END,
                worker_id = NULL, session_id = NULL, stop_pending = 0, updated_at = @now
            WHERE worker_id = @workerId
            """,
            new { holding = SwarmTaskStatus.OccupyingWorker, queued = SwarmTaskStatus.Queued, workerId, now },
            transaction);
        var removed = await connection.ExecuteAsync("DELETE FROM workers WHERE id = @workerId", new { workerId }, transaction);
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
            SELECT w.id AS Id, w.repositories AS Repositories, w.agent_auth AS AgentAuth, w.registered_at AS RegisteredAt,
                   w.last_seen_at AS LastSeenAt, w.version AS Version,
                   t.id AS TaskId, t.title AS TaskTitle, t.status AS TaskStatus,
                   (SELECT occurred_at FROM task_events
                    WHERE task_id = t.id AND kind IN @takenUp ORDER BY id DESC LIMIT 1) AS TaskTakenAt,
                   e.id AS EventId, e.kind AS EventKind, e.summary AS EventSummary, e.occurred_at AS EventAt,
                   (SELECT COUNT(*) FROM tasks WHERE worker_id = w.id AND status = @inReview) AS InReview,
                   (SELECT COUNT(*) FROM tasks WHERE worker_id = w.id AND status = @stopped) AS Stopped
            FROM workers w
            LEFT JOIN tasks t ON t.id = (SELECT id FROM tasks
                                         WHERE worker_id = w.id AND status IN @occupying
                                         ORDER BY updated_at DESC LIMIT 1)
            LEFT JOIN task_events e ON e.id = (SELECT MAX(id) FROM task_events WHERE task_id = t.id)
            ORDER BY w.id
            """,
            new
            {
                occupying = SwarmTaskStatus.OccupyingWorker,
                takenUp = TakenUp,
                inReview = SwarmTaskStatus.InReview,
                stopped = SwarmTaskStatus.Stopped,
            });
        var onlineSince = timeProvider.GetUtcNow() - options.Value.WorkerOfflineAfter;
        return rows
            .Select(r => new WorkerView(
                r.Id,
                JsonSerializer.Deserialize<List<string>>(r.Repositories) ?? [],
                Enum.TryParse<AgentAuth>(r.AgentAuth, out var auth) ? auth : AgentAuth.None,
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
                r.Version))
            .ToList();
    }

    /// <summary>Events after which a worker has the task: the scheduler gave it, or sent it back to its session.</summary>
    private static readonly string[] TakenUp = [TaskEvents.Assigned, TaskEvents.Continued, TaskEvents.ReviewRequested];

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    private sealed class WorkerRow
    {
        public string Id { get; init; } = "";
        public string Repositories { get; init; } = "";
        public string AgentAuth { get; init; } = "";
        public string RegisteredAt { get; init; } = "";
        public string? LastSeenAt { get; init; }
        public string? Version { get; init; }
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

/// <summary>What a worker is doing, as the dashboard shows it.</summary>
public enum WorkerState
{
    /// <summary>No task, and ready for one.</summary>
    Idle,

    /// <summary>Given a task whose session has not started yet.</summary>
    Starting,

    /// <summary>Running a task.</summary>
    Busy,

    /// <summary>No task and no way to sign in to Claude, so it gets none.</summary>
    NoClaude,
}

/// <summary>
/// A registered worker with the task it runs, if any; one whose agent has no way to sign in to Claude is
/// given no tasks. Its tasks in review or stopped are not running but keep their working copies, and their
/// sessions, on it. It is online while its heartbeats come; one that stopped sending them may be down or cut off
/// from NATS, and keeps its tasks all the same. Its version is that of the build it registered with; none for a worker
/// that registered before workers reported one.
/// </summary>
public sealed record WorkerView(
    string Id,
    IReadOnlyList<string> Repositories,
    AgentAuth AgentAuth,
    DateTimeOffset RegisteredAt,
    WorkerTaskView? CurrentTask,
    int TasksInReview,
    int TasksStopped,
    DateTimeOffset? LastSeenAt,
    bool Online,
    string? Version = null)
{
    public WorkerState State => CurrentTask?.Status switch
    {
        SwarmTaskStatus.Running => WorkerState.Busy,
        SwarmTaskStatus.Assigned => WorkerState.Starting,
        _ when AgentAuth == AgentAuth.None => WorkerState.NoClaude,
        _ => WorkerState.Idle,
    };
}

/// <summary>
/// The task a worker is given or runs: when the worker got it (for this run), and its latest event.
/// </summary>
public sealed record WorkerTaskView(string Id, string Title, string Status, DateTimeOffset? TakenAt, TaskEventView? LastEvent);
