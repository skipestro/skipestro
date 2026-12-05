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

        if (request.Slots < 1)
        {
            return new RegisterReply(false, "A worker needs at least one slot.");
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO workers (id, protocol_version, slots, repositories, agent_auth, registered_at)
            VALUES (@WorkerId, @ProtocolVersion, @Slots, @repositories, @agentAuth, @now)
            ON CONFLICT (id) DO UPDATE SET
                protocol_version = excluded.protocol_version,
                slots = excluded.slots,
                repositories = excluded.repositories,
                agent_auth = excluded.agent_auth
            """,
            new
            {
                request.WorkerId,
                request.ProtocolVersion,
                request.Slots,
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
            new { holding = SwarmTaskStatus.HoldingSlot, queued = SwarmTaskStatus.Queued, workerId, now },
            transaction);
        var removed = await connection.ExecuteAsync("DELETE FROM workers WHERE id = @workerId", new { workerId }, transaction);
        await transaction.CommitAsync(cancellationToken);
        return removed > 0;
    }

    public async Task<IReadOnlyList<WorkerView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string Id, long Slots, string Repositories, string AgentAuth, string RegisteredAt)>(
            "SELECT id, slots, repositories, agent_auth, registered_at FROM workers ORDER BY id");
        return rows
            .Select(r => new WorkerView(
                r.Id,
                (int)r.Slots,
                JsonSerializer.Deserialize<List<string>>(r.Repositories) ?? [],
                Enum.TryParse<AgentAuth>(r.AgentAuth, out var auth) ? auth : AgentAuth.None,
                DateTimeOffset.Parse(r.RegisteredAt, System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();
    }
}

/// <summary>A registered worker; one whose agent has no way to sign in to Claude is given no tasks.</summary>
public sealed record WorkerView(string Id, int Slots, IReadOnlyList<string> Repositories, AgentAuth AgentAuth, DateTimeOffset RegisteredAt);
