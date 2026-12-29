using System.Data;
using Dapper;

namespace Skipestro.Master.Tasks;

/// <summary>
/// The sessions of tasks: one for each time the scheduler gave a task to a worker, numbered as that assignment. At most one
/// is open, the one the task is with now; those before it stay, with why they ended. What belongs to a session rather
/// than to its task (the worker, the agent's own session id, a stop its worker has not confirmed) is kept here.
/// </summary>
internal static class TaskSessions
{
    /// <summary>Joins to a task <c>t</c> its open session as <c>s</c>, if it has one.</summary>
    public const string JoinOpen = "LEFT JOIN task_sessions s ON s.task_id = t.id AND s.ended_at IS NULL";

    /// <summary>Joins to a task <c>t</c> as <c>s</c> the session to show with it: the open one, or for a task that has ended its last.</summary>
    public const string JoinShown =
        "LEFT JOIN task_sessions s ON s.task_id = t.id AND s.number = t.assignment "
        + $"AND (s.ended_at IS NULL OR t.status IN ('{SwarmTaskStatus.Done}', '{SwarmTaskStatus.Failed}', '{SwarmTaskStatus.Cancelled}'))";

    // Why a session ended, where it did not end with its task; else it is the status the task ended in.

    /// <summary>The stopped task was queued again.</summary>
    public const string Requeued = "Requeued";

    /// <summary>A person took the worker out of the swarm.</summary>
    public const string WorkerRemoved = "WorkerRemoved";

    /// <summary>The worker registered without knowing the task.</summary>
    public const string WorkerLostTask = "WorkerLostTask";

    public static Task OpenAsync(IDbTransaction transaction, string taskId, int number, string workerId, string agent, string? model, DateTimeOffset at) =>
        transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO task_sessions (task_id, number, worker_id, agent, model, started_at)
            VALUES (@taskId, @number, @workerId, @agent, @model, @at)
            """,
            new { taskId, number, workerId, agent, model, at = at.ToString("O") },
            transaction);

    /// <summary>Notes the id the agent gave the open session; null leaves the one there is.</summary>
    public static Task NoteAgentSessionAsync(IDbTransaction transaction, string taskId, string? agentSessionId) =>
        transaction.Connection!.ExecuteAsync(
            "UPDATE task_sessions SET agent_session_id = COALESCE(@agentSessionId, agent_session_id) WHERE task_id = @taskId AND ended_at IS NULL",
            new { taskId, agentSessionId },
            transaction);

    /// <summary>Notes whether the worker still has to confirm that the open session's run ended.</summary>
    public static Task SetStopPendingAsync(IDbTransaction transaction, string taskId, bool pending) =>
        transaction.Connection!.ExecuteAsync(
            "UPDATE task_sessions SET stop_pending = @pending WHERE task_id = @taskId AND ended_at IS NULL",
            new { taskId, pending },
            transaction);

    /// <summary>
    /// Ends the task's open session, if it has one; how an earlier one ended stays as it is. What it was given and has not read is for the next one.
    /// </summary>
    public static Task EndAsync(IDbTransaction transaction, string taskId, string reason, DateTimeOffset at) =>
        transaction.Connection!.ExecuteAsync(
            """
            UPDATE task_events SET with_prompt = 0
            WHERE task_id = @taskId AND kind = 'PersonMessage' AND read_at IS NULL
                  AND EXISTS (SELECT 1 FROM task_sessions WHERE task_id = @taskId AND ended_at IS NULL);
            UPDATE task_sessions SET ended_at = @at, end_reason = @reason, stop_pending = 0
            WHERE task_id = @taskId AND ended_at IS NULL;
            """,
            new { taskId, reason, at = at.ToString("O") },
            transaction);
}
