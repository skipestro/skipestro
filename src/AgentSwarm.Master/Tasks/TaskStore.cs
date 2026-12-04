using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>A task as the API shows it.</summary>
public sealed record TaskView(
    string Id,
    string Repository,
    string Title,
    string Description,
    string Status,
    string? WorkerId,
    string? SessionId,
    int? Turns,
    decimal? CostUsd,
    long? InputTokens,
    long? OutputTokens,
    string? Error,
    string? IssueUrl,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A task branch a worker pushed, per repository, with its pull request once there is one.</summary>
public sealed record TaskChangeView(string Repository, string Branch, string CommitSha, string? PullRequestUrl = null);

/// <summary>One recorded event of a task.</summary>
public sealed record TaskEventView(long Id, string Kind, string? Summary, DateTimeOffset OccurredAt);

/// <summary>Reads and creates tasks in the master's database.</summary>
public sealed class TaskStore(SqliteDatabase database, TimeProvider timeProvider)
{
    public async Task<TaskView> CreateAsync(
        string repository,
        string title,
        string description,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().ToString("O");
        var id = Guid.NewGuid().ToString("N");
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO tasks (id, repository, title, description, status, created_at, updated_at)
            VALUES (@id, @repository, @title, @description, @status, @now, @now)
            """,
            new { id, repository, title, description, status = SwarmTaskStatus.Queued, now });
        return (await GetAsync(id, cancellationToken))!;
    }

    public async Task<IReadOnlyList<TaskView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<TaskRow>($"{SelectTasks} ORDER BY created_at DESC");
        return rows.Select(r => r.ToView()).ToList();
    }

    public async Task<TaskView?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<TaskRow>($"{SelectTasks} WHERE id = @id", new { id });
        return row?.ToView();
    }

    public async Task<IReadOnlyList<TaskEventView>> GetEventsAsync(string taskId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<EventRow>(
            """
            SELECT id AS Id, kind AS Kind, summary AS Summary, occurred_at AS OccurredAt
            FROM task_events WHERE task_id = @taskId ORDER BY id
            """,
            new { taskId });
        return rows.Select(r => new TaskEventView(r.Id, r.Kind, r.Summary, DateTimeOffset.Parse(r.OccurredAt, System.Globalization.CultureInfo.InvariantCulture))).ToList();
    }

    public async Task<IReadOnlyList<TaskChangeView>> GetChangesAsync(string taskId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<TaskChangeView>(
            """
            SELECT repository AS Repository, branch AS Branch, commit_sha AS CommitSha, pr_url AS PullRequestUrl
            FROM task_changes WHERE task_id = @taskId ORDER BY repository
            """,
            new { taskId });
        return rows.ToList();
    }

    private const string SelectTasks =
        """
        SELECT id AS Id, repository AS Repository, title AS Title, description AS Description,
               status AS Status, worker_id AS WorkerId, session_id AS SessionId,
               turns AS Turns, cost_usd AS CostUsd, input_tokens AS InputTokens,
               output_tokens AS OutputTokens, error AS Error, issue_url AS IssueUrl, created_at AS CreatedAt, updated_at AS UpdatedAt
        FROM tasks
        """;

    private sealed class TaskRow
    {
        public string Id { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";
        public string Status { get; init; } = "";
        public string? WorkerId { get; init; }
        public string? SessionId { get; init; }
        public long? Turns { get; init; }
        public string? CostUsd { get; init; }
        public long? InputTokens { get; init; }
        public long? OutputTokens { get; init; }
        public string? Error { get; init; }
        public string? IssueUrl { get; init; }
        public string CreatedAt { get; init; } = "";
        public string UpdatedAt { get; init; } = "";

        public TaskView ToView() => new(
            Id,
            Repository,
            Title,
            Description,
            Status,
            WorkerId,
            SessionId,
            (int?)Turns,
            CostUsd is null ? null : decimal.Parse(CostUsd, System.Globalization.CultureInfo.InvariantCulture),
            InputTokens,
            OutputTokens,
            Error,
            IssueUrl,
            DateTimeOffset.Parse(CreatedAt, System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(UpdatedAt, System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed class EventRow
    {
        public long Id { get; init; }
        public string Kind { get; init; } = "";
        public string? Summary { get; init; }
        public string OccurredAt { get; init; } = "";
    }
}
