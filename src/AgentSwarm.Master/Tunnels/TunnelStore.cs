using System.Text.Json;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tunnels;

/// <summary>The tunnels to keep, in the database rather than the settings, so that adding one takes neither administrator rights nor a restart.</summary>
public sealed class TunnelStore(SqliteDatabase database)
{
    public async Task<IReadOnlyList<Tunnel>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<TunnelRow>(
            "SELECT name AS Name, target AS Target, host_keys AS HostKeys, ports AS Ports, runs AS Runs FROM tunnels ORDER BY name");
        return rows
            .Select(r => new Tunnel(
                r.Name,
                r.Target,
                JsonSerializer.Deserialize<List<string>>(r.HostKeys) ?? [],
                JsonSerializer.Deserialize<List<int>>(r.Ports) ?? [],
                r.Runs != 0))
            .ToList();
    }

    /// <summary>Adds a tunnel, or replaces the one of that name; whether its worker is to run stays as it was, at first not.</summary>
    public async Task SaveAsync(Tunnel tunnel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO tunnels (name, target, host_keys, ports) VALUES (@Name, @Target, @hostKeys, @ports)
            ON CONFLICT (name) DO UPDATE SET target = excluded.target, host_keys = excluded.host_keys, ports = excluded.ports
            """,
            new
            {
                tunnel.Name,
                tunnel.Target,
                hostKeys = JsonSerializer.Serialize(tunnel.HostKeys),
                ports = JsonSerializer.Serialize(tunnel.Ports),
            });
    }

    /// <summary>Says whether the master is to keep the worker there running; returns false if there is no such tunnel.</summary>
    public async Task<bool> SetRunsAsync(string name, bool runs, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync("UPDATE tunnels SET runs = @runs WHERE name = @name", new { name, runs = runs ? 1 : 0 }) > 0;
    }

    /// <summary>Returns false if there is no such tunnel.</summary>
    public async Task<bool> RemoveAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync("DELETE FROM tunnels WHERE name = @name", new { name }) > 0;
    }

    private sealed class TunnelRow
    {
        public string Name { get; init; } = "";
        public string Target { get; init; } = "";
        public string HostKeys { get; init; } = "[]";
        public string Ports { get; init; } = "[]";
        public long Runs { get; init; }
    }
}
