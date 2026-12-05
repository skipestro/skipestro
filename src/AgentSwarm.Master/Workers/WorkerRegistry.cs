using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Master.Tasks;
using Dapper;

namespace AgentSwarm.Master.Workers;

/// <summary>Accepts or refuses workers and records the accepted ones.</summary>
public sealed class WorkerRegistry(SqliteDatabase database, TimeProvider timeProvider)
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
            INSERT INTO workers (id, protocol_version, repositories, agent_auth, registered_at)
            VALUES (@WorkerId, @ProtocolVersion, @repositories, @agentAuth, @now)
            ON CONFLICT (id) DO UPDATE SET
                protocol_version = excluded.protocol_version,
                repositories = excluded.repositories,
                agent_auth = excluded.agent_auth
            """,
            new
            {
                request.WorkerId,
                request.ProtocolVersion,
                repositories = JsonSerializer.Serialize(request.Repositories),
                agentAuth = request.AgentAuth.ToString(),
                now = timeProvider.GetUtcNow().ToString("O"),
            });

        return new RegisterReply(true);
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

    public async Task<IReadOnlyList<WorkerView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string Id, string Repositories, string AgentAuth, string RegisteredAt, string? TaskId, string? TaskTitle)>(
            """
            SELECT w.id, w.repositories, w.agent_auth, w.registered_at, t.id, t.title
            FROM workers w
            LEFT JOIN tasks t ON t.id = (SELECT id FROM tasks
                                         WHERE worker_id = w.id AND status IN @occupying
                                         ORDER BY updated_at DESC LIMIT 1)
            ORDER BY w.id
            """,
            new { occupying = SwarmTaskStatus.OccupyingWorker });
        return rows
            .Select(r => new WorkerView(
                r.Id,
                JsonSerializer.Deserialize<List<string>>(r.Repositories) ?? [],
                Enum.TryParse<AgentAuth>(r.AgentAuth, out var auth) ? auth : AgentAuth.None,
                DateTimeOffset.Parse(r.RegisteredAt, System.Globalization.CultureInfo.InvariantCulture),
                r.TaskId is null ? null : new WorkerTaskView(r.TaskId, r.TaskTitle ?? "")))
            .ToList();
    }
}

/// <summary>
/// A registered worker with the task it runs, if any; one whose agent has no way to sign in to Claude is
/// given no tasks.
/// </summary>
public sealed record WorkerView(
    string Id,
    IReadOnlyList<string> Repositories,
    AgentAuth AgentAuth,
    DateTimeOffset RegisteredAt,
    WorkerTaskView? CurrentTask);

/// <summary>The task a worker is given or runs.</summary>
public sealed record WorkerTaskView(string Id, string Title);
