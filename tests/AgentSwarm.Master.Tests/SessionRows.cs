using System.Data;
using Dapper;

namespace AgentSwarm.Master.Tests;

/// <summary>Puts tasks with workers and takes them away again, for tests that need no scheduler for it.</summary>
internal static class SessionRows
{
    /// <summary>Gives the task a session on the worker as its assignment of that number, in place of the one it may have.</summary>
    public static async Task GiveAsync(this IDbConnection connection, string task, string worker, int number = 1, bool stopPending = false)
    {
        await connection.ExecuteAsync("DELETE FROM task_sessions WHERE task_id = @task", new { task });
        await connection.ExecuteAsync("UPDATE tasks SET assignment = @number WHERE id = @task", new { task, number });
        await connection.ExecuteAsync(
            "INSERT INTO task_sessions (task_id, number, worker_id, stop_pending, started_at) VALUES (@task, @number, @worker, @stopPending, '2026-01-01T00:00:00Z')",
            new { task, number, worker, stopPending });
    }

    /// <summary>Ends the task's session, so that no worker has it.</summary>
    public static Task TakeAwayAsync(this IDbConnection connection, string task) =>
        connection.ExecuteAsync("UPDATE task_sessions SET ended_at = '2026-01-02T00:00:00Z', end_reason = 'WorkerRemoved' WHERE task_id = @task AND ended_at IS NULL", new { task });
}
