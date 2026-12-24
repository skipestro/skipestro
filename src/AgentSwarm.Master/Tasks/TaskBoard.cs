using System.Globalization;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// A task as a board shows it. <paramref name="Waiting"/> is set for one that goes nowhere without a person outside a
/// review, and <paramref name="Note"/> says why, or why no worker can take a queued one.
/// </summary>
public sealed record BoardCard(
    string Id,
    string Title,
    string Repository,
    string Status,
    bool Waiting,
    string? Note,
    string? WorkerId,
    string? IssueUrl,
    IReadOnlyList<string> PullRequests,
    DateTimeOffset UpdatedAt);

/// <summary>
/// The tasks for a board that asks often: the drafts, those going on and the latest ended ones, without the
/// descriptions and logs that make the full list heavy.
/// </summary>
public sealed class TaskBoard(SqliteDatabase database, TaskAttention attention, TimeProvider timeProvider)
{
    /// <summary>How many done and cancelled tasks the board keeps.</summary>
    public const int EndedTasks = 15;

    /// <summary>The cards, the latest changed first.</summary>
    public async Task<IReadOnlyList<BoardCard>> ListAsync(CancellationToken cancellationToken)
    {
        var reasons = (await attention.ListAsync(cancellationToken)).ToDictionary(i => i.TaskId, i => i.Reason);
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CardRow>(
            """
            SELECT t.id AS Id, t.title AS Title, t.repository AS Repository, t.status AS Status, t.worker_id AS WorkerId,
                   t.error AS Error, t.issue_url AS IssueUrl, t.updated_at AS UpdatedAt,
                   (SELECT GROUP_CONCAT(c.pr_url, ' ') FROM task_changes c WHERE c.task_id = t.id) AS PullRequests,
                   CASE WHEN t.status = @running
                        THEN (SELECT e.summary FROM task_events e WHERE e.task_id = t.id ORDER BY e.id DESC LIMIT 1) END AS LastEvent
            FROM tasks t
            WHERE t.status NOT IN @ended AND (t.status <> @failed OR t.updated_at >= @since)
               OR t.id IN (SELECT id FROM tasks WHERE status IN @ended ORDER BY updated_at DESC LIMIT @limit)
            ORDER BY t.updated_at DESC
            """,
            new
            {
                running = SwarmTaskStatus.Running,
                failed = SwarmTaskStatus.Failed,
                ended = new[] { SwarmTaskStatus.Done, SwarmTaskStatus.Cancelled },
                since = (timeProvider.GetUtcNow() - TaskAttention.RecentFailures).ToString("O"),
                limit = EndedTasks,
            });
        return rows.Select(row =>
        {
            var atTerminal = TerminalWait.Is(row.LastEvent);
            return new BoardCard(
                row.Id,
                row.Title,
                row.Repository,
                row.Status,
                atTerminal || row.Status is SwarmTaskStatus.AwaitingAnswer or SwarmTaskStatus.Stopped or SwarmTaskStatus.Failed,
                atTerminal ? row.LastEvent : reasons.GetValueOrDefault(row.Id) ?? row.Error,
                row.WorkerId,
                row.IssueUrl,
                row.PullRequests?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [],
                DateTimeOffset.Parse(row.UpdatedAt, CultureInfo.InvariantCulture));
        }).ToList();
    }

    private sealed class CardRow
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Status { get; init; } = "";
        public string? WorkerId { get; init; }
        public string? Error { get; init; }
        public string? IssueUrl { get; init; }
        public string? PullRequests { get; init; }
        public string? LastEvent { get; init; }
        public string UpdatedAt { get; init; } = "";
    }
}
