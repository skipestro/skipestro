using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>A task that waits for a person, and why.</summary>
public sealed record AttentionItem(string TaskId, string Title, string Status, string Reason, DateTimeOffset UpdatedAt);

/// <summary>
/// Finds the tasks that go nowhere until a person acts: stopped ones, recently failed ones, and queued ones that
/// no registered worker able to sign in to Claude can take, because none serves all of their repositories.
/// </summary>
public sealed class TaskAttention(SqliteDatabase database, TimeProvider timeProvider)
{
    /// <summary>How long a failed task stays on the list; it stays failed until someone starts it again.</summary>
    public static readonly TimeSpan RecentFailures = TimeSpan.FromDays(7);

    /// <summary>The tasks that wait for a person, the longest waiting first.</summary>
    public async Task<IReadOnlyList<AttentionItem>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var since = (timeProvider.GetUtcNow() - RecentFailures).ToString("O");
        var tasks = await connection.QueryAsync<TaskRow>(
            """
            SELECT id AS Id, title AS Title, status AS Status, error AS Error, stop_pending AS StopPending,
                   updated_at AS UpdatedAt
            FROM tasks
            WHERE status IN @waiting OR (status = @failed AND updated_at >= @since)
            ORDER BY updated_at
            """,
            new
            {
                waiting = new[] { SwarmTaskStatus.Stopped, SwarmTaskStatus.Queued },
                failed = SwarmTaskStatus.Failed,
                since,
            });
        var workers = (await connection.QueryAsync<string>(
                "SELECT repositories FROM workers WHERE agent_auth <> @noAuth",
                new { noAuth = nameof(AgentAuth.None) }))
            .Select(r => (JsonSerializer.Deserialize<List<string>>(r) ?? []).ToHashSet(StringComparer.Ordinal))
            .ToList();
        var repositories = (await connection.QueryAsync<(string TaskId, string Repository)>(
                """
                SELECT r.task_id, r.repository FROM task_repositories r JOIN tasks t ON t.id = r.task_id
                WHERE t.status = @queued ORDER BY r.path, r.repository
                """,
                new { queued = SwarmTaskStatus.Queued }))
            .ToLookup(r => r.TaskId, r => r.Repository);

        var items = new List<AttentionItem>();
        foreach (var task in tasks)
        {
            var reason = task.Status switch
            {
                SwarmTaskStatus.Stopped when task.StopPending => "Stopping: waits for its worker to end the run.",
                SwarmTaskStatus.Stopped => "Stopped: continue it, queue it again or cancel it.",
                SwarmTaskStatus.Failed => string.IsNullOrWhiteSpace(task.Error) ? "Failed." : task.Error,
                _ => NoWorkerFor(repositories[task.Id].ToList(), workers),
            };
            if (reason is not null)
            {
                items.Add(new AttentionItem(task.Id, task.Title, task.Status, reason, DateTimeOffset.Parse(task.UpdatedAt, System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        return items;
    }

    /// <summary>Why no worker can take a queued task with these repositories, or null if one can.</summary>
    private static string? NoWorkerFor(List<string> repositories, List<HashSet<string>> workers) =>
        workers.Any(w => repositories.All(w.Contains))
            ? null
            : workers.Count == 0
                ? "Queued: no worker that can sign in to Claude has registered."
                : $"Queued: no worker that can sign in to Claude serves {string.Join(", ", repositories)}.";

    private sealed class TaskRow
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Status { get; init; } = "";
        public string? Error { get; init; }
        public bool StopPending { get; init; }
        public string UpdatedAt { get; init; } = "";
    }
}
