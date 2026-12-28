using System.Data;
using System.Globalization;
using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// One run of a task: what an agent made of it from being given it, sent back to it or told to go on until its result.
/// A list of runs leaves <paramref name="Report"/> out and tells only its <paramref name="ReportLength"/>.
/// </summary>
/// <param name="Number">Which run of the task it was, from 1.</param>
/// <param name="Outcome">How it ended for its worker; <paramref name="Error"/> says why it came to nothing.</param>
/// <param name="Report">What the agent said last, whole.</param>
/// <param name="Changes">The branches the worker pushed; a later run may have rewritten them.</param>
public sealed record TaskRunView(
    int Number,
    string? WorkerId,
    string? Agent,
    string? Model,
    string? SessionId,
    TaskOutcome Outcome,
    string? Error,
    int ReportLength,
    string? Report,
    IReadOnlyList<RepositoryChange> Changes,
    DateTimeOffset? StartedAt,
    DateTimeOffset FinishedAt);

/// <summary>
/// The runs of tasks that brought a result, each a step of one session: a session sent back or told to go on runs again. The
/// task itself has only its present state, which the next run replaces; a run is never changed.
/// </summary>
public sealed class SessionRuns(SqliteDatabase database)
{
    private const string Columns =
        """
        number AS Number, worker_id AS WorkerId, agent AS Agent, model AS Model, session_id AS SessionId, outcome AS Outcome,
        error AS Error, COALESCE(LENGTH(report), 0) AS ReportLength, changes AS Changes, started_at AS StartedAt, finished_at AS FinishedAt
        """;

    /// <summary>The runs of a task, oldest first, without their reports.</summary>
    public async Task<IReadOnlyList<TaskRunView>> ListAsync(string taskId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<RunRow>($"SELECT {Columns} FROM session_runs WHERE task_id = @taskId ORDER BY number", new { taskId });
        return rows.Select(r => r.ToView()).ToList();
    }

    /// <summary>A run of a task with its report, or null if there is none of that number.</summary>
    public async Task<TaskRunView?> GetAsync(string taskId, int number, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<RunRow>(
            $"SELECT {Columns}, report AS Report FROM session_runs WHERE task_id = @taskId AND number = @number",
            new { taskId, number });
        return row?.ToView();
    }

    /// <summary>The report of the task's last run; null if it has none.</summary>
    public async Task<string?> LastReportAsync(string taskId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.QueryFirstOrDefaultAsync<string?>(
            "SELECT report FROM session_runs WHERE task_id = @taskId ORDER BY number DESC LIMIT 1",
            new { taskId });
    }

    /// <summary>The report of the task's last run if the task has changed nothing, so that the report is all there is of it.</summary>
    internal static Task<string?> ReportWithoutChangesAsync(IDbTransaction transaction, string taskId) =>
        transaction.Connection!.QueryFirstOrDefaultAsync<string?>(
            """
            SELECT report FROM session_runs
            WHERE task_id = @taskId AND NOT EXISTS (SELECT 1 FROM task_changes WHERE task_id = @taskId)
            ORDER BY number DESC LIMIT 1
            """,
            new { taskId },
            transaction);

    /// <summary>Records the run a worker's result ends; it began when the task was last given to the worker.</summary>
    internal static Task AddAsync(IDbTransaction transaction, string workerId, TaskResult result, string? error, DateTimeOffset at) =>
        transaction.Connection!.ExecuteAsync(
            $"""
            INSERT INTO session_runs (task_id, number, session, worker_id, agent, model, session_id, outcome, error, report, changes, started_at, finished_at)
            SELECT t.id, (SELECT COALESCE(MAX(r.number), 0) + 1 FROM session_runs r WHERE r.task_id = t.id),
                   s.number, @workerId, t.agent, t.model, COALESCE(@SessionId, s.agent_session_id), @outcome, @error, @report, @changes,
                   (SELECT e.occurred_at FROM task_events e WHERE e.task_id = t.id AND e.kind IN @takenUp ORDER BY e.id DESC LIMIT 1), @at
            FROM tasks t {TaskSessions.JoinOpen} WHERE t.id = @TaskId
            """,
            new
            {
                result.TaskId,
                workerId,
                result.SessionId,
                outcome = result.Outcome.ToString(),
                error,
                report = string.IsNullOrWhiteSpace(result.Report) ? null : result.Report,
                changes = JsonSerializer.Serialize(result.Changes ?? []),
                takenUp = TaskEvents.TakenUp,
                at = at.ToString("O"),
            },
            transaction);

    private sealed class RunRow
    {
        public long Number { get; init; }
        public string? WorkerId { get; init; }
        public string? Agent { get; init; }
        public string? Model { get; init; }
        public string? SessionId { get; init; }
        public string Outcome { get; init; } = "";
        public string? Error { get; init; }
        public long ReportLength { get; init; }
        public string? Report { get; init; }
        public string Changes { get; init; } = "[]";
        public string? StartedAt { get; init; }
        public string FinishedAt { get; init; } = "";

        public TaskRunView ToView() => new(
            (int)Number,
            WorkerId,
            Agent,
            Model,
            SessionId,
            Enum.Parse<TaskOutcome>(Outcome),
            Error,
            (int)ReportLength,
            Report,
            JsonSerializer.Deserialize<List<RepositoryChange>>(Changes) ?? [],
            StartedAt is null ? null : DateTimeOffset.Parse(StartedAt, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(FinishedAt, CultureInfo.InvariantCulture));
    }
}
