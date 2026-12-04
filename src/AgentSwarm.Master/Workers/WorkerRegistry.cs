using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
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
            INSERT INTO workers (id, protocol_version, slots, repositories, registered_at)
            VALUES (@WorkerId, @ProtocolVersion, @Slots, @repositories, @now)
            ON CONFLICT (id) DO UPDATE SET
                protocol_version = excluded.protocol_version,
                slots = excluded.slots,
                repositories = excluded.repositories
            """,
            new
            {
                request.WorkerId,
                request.ProtocolVersion,
                request.Slots,
                repositories = JsonSerializer.Serialize(request.Repositories),
                now = timeProvider.GetUtcNow().ToString("O"),
            });

        return new RegisterReply(true);
    }
}
