using System.Globalization;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Catalog;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// A task as a board shows it. <paramref name="Waiting"/> is set for one that goes nowhere without a person outside a
/// review, and <paramref name="Note"/> says why, or why no worker can take a queued one. <paramref name="Stopping"/> is set
/// for a stopped one that nothing can be done with until its worker confirms the stop. <paramref name="Tokens"/> are
/// those in and out together; the cost is null when no model it ran on has a price. <paramref name="TakenAt"/> is when
/// the worker that has the task now was given it, or null while none works on it. The repository of a task on a
/// workspace is the workspace's root.
/// </summary>
public sealed record BoardCard(
    string Id,
    string Title,
    string Repository,
    string? Workspace,
    string Status,
    bool Waiting,
    bool Stopping,
    string? Note,
    string? WorkerId,
    string? Agent,
    long? Tokens,
    decimal? CostUsd,
    long? IssueNumber,
    string? IssueUrl,
    IReadOnlyList<BoardChange> Changes,
    DateTimeOffset? TakenAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// What a task pushed to one repository, enough to show its diff: <paramref name="CommitSha"/> on
/// <paramref name="Branch"/> against <paramref name="BaseBranch"/>, null for a repository no longer in the catalog.
/// <paramref name="Path"/> is where the repository lies in its workspace, empty for the root.
/// </summary>
public sealed record BoardChange(string Repository, string Path, string Branch, string? BaseBranch, string CommitSha, string? PullRequestUrl);

/// <summary>
/// The tasks for a board that asks often: the drafts, those going on and the latest ended ones, without the
/// descriptions and logs that make the full list heavy.
/// </summary>
public sealed class TaskBoard(SqliteDatabase database, TaskAttention attention, ICatalog catalog, TimeProvider timeProvider)
{
    /// <summary>How many done and cancelled tasks the board keeps.</summary>
    public const int EndedTasks = 15;

    /// <summary>The cards, the latest changed first.</summary>
    public async Task<IReadOnlyList<BoardCard>> ListAsync(CancellationToken cancellationToken)
    {
        var reasons = (await attention.ListAsync(cancellationToken)).ToDictionary(i => i.TaskId, i => i.Reason);
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = (await connection.QueryAsync<CardRow>(
            $"""
            SELECT t.id AS Id, t.title AS Title, t.repository AS Repository, t.workspace AS Workspace, t.status AS Status, s.worker_id AS WorkerId, t.agent AS Agent,
                   t.status = @stopped AND COALESCE(s.stop_pending, 0) AS Stopping,
                   t.error AS Error, t.issue_number AS IssueNumber, t.issue_url AS IssueUrl, t.updated_at AS UpdatedAt,
                   (SELECT SUM(u.input_tokens + u.cache_creation_tokens + u.cache_read_tokens + u.output_tokens)
                    FROM message_usage u WHERE u.task_id = t.id) AS Tokens,
                   (SELECT SUM(u.cost_micro_usd) FROM message_usage u WHERE u.task_id = t.id) AS CostMicroUsd,
                   CASE WHEN t.status IN @occupying
                        THEN (SELECT e.occurred_at FROM task_events e
                              WHERE e.task_id = t.id AND e.kind IN @takenUp ORDER BY e.id DESC LIMIT 1) END AS TakenAt,
                   CASE WHEN t.status = @running
                        THEN (SELECT e.summary FROM task_events e WHERE e.task_id = t.id ORDER BY e.id DESC LIMIT 1) END AS LastEvent
            FROM tasks t {TaskSessions.JoinShown}
            WHERE t.status NOT IN @ended AND (t.status <> @failed OR t.updated_at >= @since)
               OR t.id IN (SELECT id FROM tasks WHERE status IN @ended ORDER BY updated_at DESC LIMIT @limit)
            ORDER BY t.updated_at DESC
            """,
            new
            {
                running = SwarmTaskStatus.Running,
                stopped = SwarmTaskStatus.Stopped,
                occupying = SwarmTaskStatus.OccupyingWorker,
                takenUp = TaskEvents.TakenUp,
                failed = SwarmTaskStatus.Failed,
                ended = new[] { SwarmTaskStatus.Done, SwarmTaskStatus.Cancelled },
                since = (timeProvider.GetUtcNow() - TaskAttention.RecentFailures).ToString("O"),
                limit = EndedTasks,
            })).ToList();
        var changes = (await connection.QueryAsync<ChangeRow>(
            """
            SELECT c.task_id AS TaskId, c.repository AS Repository, COALESCE(r.path, '') AS Path, c.branch AS Branch,
                   r.base_branch AS BaseBranch, c.commit_sha AS CommitSha, c.pr_url AS PullRequestUrl
            FROM task_changes c
            LEFT JOIN task_repositories r ON r.task_id = c.task_id AND r.repository = c.repository
            WHERE c.task_id IN @ids
            ORDER BY r.path, c.repository
            """,
            new { ids = rows.Select(r => r.Id).ToArray() })).ToLookup(c => c.TaskId);
        return rows.Select(row =>
        {
            var atTerminal = TerminalWait.Is(row.LastEvent);
            return new BoardCard(
                row.Id,
                row.Title,
                row.Repository,
                row.Workspace,
                row.Status,
                atTerminal || row.Status is SwarmTaskStatus.Stopped or SwarmTaskStatus.Failed,
                row.Stopping != 0,
                atTerminal ? row.LastEvent : reasons.GetValueOrDefault(row.Id) ?? row.Error,
                row.WorkerId,
                row.Agent,
                row.Tokens,
                row.CostMicroUsd / 1_000_000m,
                row.IssueNumber,
                row.IssueUrl,
                changes[row.Id].Select(c => new BoardChange(
                    c.Repository,
                    c.Path,
                    c.Branch,
                    c.BaseBranch ?? catalog.Current.Repositories.GetValueOrDefault(c.Repository)?.BaseBranch,
                    c.CommitSha,
                    c.PullRequestUrl)).ToList(),
                row.TakenAt is null ? null : DateTimeOffset.Parse(row.TakenAt, CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(row.UpdatedAt, CultureInfo.InvariantCulture));
        }).ToList();
    }

    private sealed class CardRow
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Repository { get; init; } = "";
        public string? Workspace { get; init; }
        public string Status { get; init; } = "";
        public string? WorkerId { get; init; }
        public string? Agent { get; init; }
        public long Stopping { get; init; }
        public long? Tokens { get; init; }
        public long? CostMicroUsd { get; init; }
        public string? Error { get; init; }
        public long? IssueNumber { get; init; }
        public string? IssueUrl { get; init; }
        public string? LastEvent { get; init; }
        public string? TakenAt { get; init; }
        public string UpdatedAt { get; init; } = "";
    }

    private sealed class ChangeRow
    {
        public string TaskId { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Path { get; init; } = "";
        public string Branch { get; init; } = "";
        public string? BaseBranch { get; init; }
        public string CommitSha { get; init; } = "";
        public string? PullRequestUrl { get; init; }
    }
}
