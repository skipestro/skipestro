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
    string? Workspace,
    string? Model,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A task branch a worker pushed, per repository, with its pull request once there is one.</summary>
public sealed record TaskChangeView(string Repository, string Branch, string CommitSha, string? PullRequestUrl = null);

/// <summary>A repository of a task's working copy: its folder there and the base branch it was given, if not the catalog's.</summary>
public sealed record TaskRepositoryView(string Repository, string Path, string? BaseBranch);

/// <summary>One recorded event of a task.</summary>
public sealed record TaskEventView(long Id, string Kind, string? Summary, DateTimeOffset OccurredAt);

/// <summary>What became of a request to start a task again.</summary>
public enum RetryOutcome
{
    Queued,
    NotFound,

    /// <summary>The task is not failed or cancelled.</summary>
    NotEnded,
}

/// <summary>Reads and creates tasks in the master's database.</summary>
public sealed class TaskStore(SqliteDatabase database, TimeProvider timeProvider)
{
    /// <summary>
    /// Queues a task on <paramref name="repository"/>; without a target it is worked on alone, and
    /// without a model on the master's default.
    /// </summary>
    public async Task<TaskView> CreateAsync(
        string repository,
        string title,
        string description,
        CancellationToken cancellationToken,
        TaskTarget? target = null,
        string? model = null)
    {
        target ??= TaskTarget.Alone(repository);
        var now = timeProvider.GetUtcNow().ToString("O");
        var id = Guid.NewGuid().ToString("N");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO tasks (id, repository, workspace, title, description, status, model, created_at, updated_at)
            VALUES (@id, @repository, @workspace, @title, @description, @status, @model, @now, @now)
            """,
            new { id, repository, workspace = target.Workspace, title, description, status = SwarmTaskStatus.Queued, model, now },
            transaction);
        await AddRepositoriesAsync(transaction, id, target);
        await transaction.CommitAsync(cancellationToken);
        return (await GetAsync(id, cancellationToken))!;
    }

    // Heads a person's note on a retry in the new session's prompt.
    internal const string RetryNote =
        "A person started this task again. Work pushed by earlier attempts, if any, is on the task branches. Their note:\n\n";

    /// <summary>
    /// Queues a failed or cancelled task again, as a new session on whichever worker takes it: the master
    /// forgets what it pushed before (the new session starts from the task branches), and its issue, if it
    /// has one, is told it is taken again. A <paramref name="note"/> goes to the new session with the task.
    /// </summary>
    public async Task<RetryOutcome> RetryAsync(string id, CancellationToken cancellationToken, string? note = null)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var requeued = await connection.ExecuteAsync(
            """
            UPDATE tasks
            SET status = @queued, worker_id = NULL, session_id = NULL, error = NULL, review_cursor = 0,
                pending_message = @message, issue_reported = NULL, updated_at = @now
            WHERE id = @id AND status IN (@failed, @cancelled)
            """,
            new
            {
                id,
                message = string.IsNullOrWhiteSpace(note) ? null : RetryNote + note.Trim(),
                queued = SwarmTaskStatus.Queued,
                failed = SwarmTaskStatus.Failed,
                cancelled = SwarmTaskStatus.Cancelled,
                now = timeProvider.GetUtcNow().ToString("O"),
            },
            transaction);
        if (requeued == 0)
        {
            var exists = await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tasks WHERE id = @id", new { id }, transaction) > 0;
            return exists ? RetryOutcome.NotEnded : RetryOutcome.NotFound;
        }

        await connection.ExecuteAsync("DELETE FROM task_changes WHERE task_id = @id", new { id }, transaction);
        await TaskEvents.AddAsync(transaction, id, TaskEvents.Retried, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), timeProvider.GetUtcNow());
        await transaction.CommitAsync(cancellationToken);
        return RetryOutcome.Queued;
    }

    /// <summary>Records the repositories of a new task's working copy.</summary>
    internal static Task AddRepositoriesAsync(System.Data.IDbTransaction transaction, string taskId, TaskTarget target) =>
        transaction.Connection!.ExecuteAsync(
            "INSERT INTO task_repositories (task_id, repository, path, base_branch) VALUES (@taskId, @Repository, @Path, @BaseBranch)",
            target.Repositories.Select(r => new { taskId, r.Repository, r.Path, r.BaseBranch }),
            transaction);

    public async Task<IReadOnlyList<TaskRepositoryView>> GetRepositoriesAsync(string taskId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<TaskRepositoryView>(
            """
            SELECT repository AS Repository, path AS Path, base_branch AS BaseBranch
            FROM task_repositories WHERE task_id = @taskId ORDER BY path, repository
            """,
            new { taskId });
        return rows.ToList();
    }

    public async Task<IReadOnlyList<TaskView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<TaskRow>($"{SelectTasks} ORDER BY created_at DESC");
        return rows.Select(r => r.ToView()).ToList();
    }

    /// <summary>The number of tasks in each status; a status no task is in is left out.</summary>
    public async Task<IReadOnlyDictionary<string, int>> CountByStatusAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string Status, long Count)>("SELECT status, COUNT(*) FROM tasks GROUP BY status");
        return rows.ToDictionary(r => r.Status, r => (int)r.Count, StringComparer.Ordinal);
    }

    public async Task<TaskView?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<TaskRow>($"{SelectTasks} WHERE id = @id", new { id });
        return row?.ToView();
    }

    public Task<IReadOnlyList<TaskEventView>> GetEventsAsync(string taskId, CancellationToken cancellationToken) =>
        GetEventsAsync(taskId, 0, int.MaxValue, cancellationToken);

    /// <summary>At most <paramref name="limit"/> events of a task recorded after the one with id <paramref name="afterId"/>, oldest first.</summary>
    public async Task<IReadOnlyList<TaskEventView>> GetEventsAsync(string taskId, long afterId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<EventRow>(
            """
            SELECT id AS Id, kind AS Kind, summary AS Summary, occurred_at AS OccurredAt
            FROM task_events WHERE task_id = @taskId AND id > @afterId ORDER BY id LIMIT @limit
            """,
            new { taskId, afterId, limit });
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
               turns AS Turns,
               (SELECT SUM(cost_micro_usd) FROM message_usage u WHERE u.task_id = tasks.id) AS CostMicroUsd,
               (SELECT SUM(input_tokens + cache_creation_tokens + cache_read_tokens) FROM message_usage u WHERE u.task_id = tasks.id) AS InputTokens,
               (SELECT SUM(output_tokens) FROM message_usage u WHERE u.task_id = tasks.id) AS OutputTokens,
               error AS Error, issue_url AS IssueUrl, workspace AS Workspace, model AS Model, created_at AS CreatedAt, updated_at AS UpdatedAt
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
        public long? CostMicroUsd { get; init; }
        public long? InputTokens { get; init; }
        public long? OutputTokens { get; init; }
        public string? Error { get; init; }
        public string? IssueUrl { get; init; }
        public string? Workspace { get; init; }
        public string? Model { get; init; }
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
            CostMicroUsd / 1_000_000m,
            InputTokens,
            OutputTokens,
            Error,
            IssueUrl,
            Workspace,
            Model,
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
