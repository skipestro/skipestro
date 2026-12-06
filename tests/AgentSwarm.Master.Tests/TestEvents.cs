using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tests;

/// <summary>Events as a worker would send them: under the assignment the task currently has.</summary>
internal static class TestEvents
{
    /// <summary>The payload with the task's current assignment number, unless it already names one.</summary>
    public static async Task<T> CurrentAsync<T>(SqliteDatabase database, string taskId, T payload, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var assignment = await connection.ExecuteScalarAsync<int?>("SELECT assignment FROM tasks WHERE id = @taskId", new { taskId }) ?? 0;
        object stamped = payload!;
        stamped = stamped switch
        {
            TaskProgress { Assignment: 0 } p => p with { Assignment = assignment },
            TaskResult { Assignment: 0 } r => r with { Assignment = assignment },
            _ => stamped,
        };
        return (T)stamped;
    }
}
