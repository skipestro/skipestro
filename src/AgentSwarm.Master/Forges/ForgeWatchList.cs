using AgentSwarm.Forges;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Forges;

/// <summary>What the tasks want to know of one forge: the issues they came from or may come from, and the tasks' pull requests there.</summary>
public sealed class ForgeWatchList(SqliteDatabase database, ConnectedForge forge, string importLabel) : IForgeWatchList
{
    private readonly Dictionary<string, string> _projects = forge.Repositories.ToDictionary(r => r.Name, r => r.Project, StringComparer.Ordinal);

    /// <summary>All where issues are taken by a label, else those with an issue whose task has not ended.</summary>
    public async Task<IReadOnlyList<string>> GetIssueProjectsAsync(CancellationToken cancellationToken)
    {
        IEnumerable<string> repositories = _projects.Keys;
        if (string.IsNullOrWhiteSpace(importLabel))
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            repositories = await connection.QueryAsync<string>(
                "SELECT DISTINCT issue_repository FROM tasks WHERE issue_number IS NOT NULL AND issue_repository IN @repositories AND status NOT IN @ended ORDER BY issue_repository",
                new { repositories = _projects.Keys, ended = ForgeObserver.Ended });
        }

        return [.. repositories.Select(r => _projects[r]).Distinct(StringComparer.Ordinal)];
    }

    public async Task<IReadOnlyList<WatchedPullRequest>> GetPullRequestsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var pulls = await connection.QueryAsync<(string Repository, long Number)>(
            """
            SELECT c.repository, c.pr_number FROM task_changes c JOIN tasks t ON t.id = c.task_id
            WHERE c.pr_number IS NOT NULL AND c.repository IN @repositories AND t.status NOT IN @ended
            ORDER BY t.created_at, c.repository
            """,
            new { repositories = _projects.Keys, ended = ForgeObserver.Ended });
        return [.. pulls.Select(p => new WatchedPullRequest(_projects[p.Repository], p.Number)).Distinct()];
    }
}
