using System.Globalization;
using System.Text;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Shows on a forge what became of the tasks: opens pull requests for pushed branches, and tells issues of their tasks by
/// comments. A task's state lives in the master's database only.
/// </summary>
/// <remarks>
/// Every forge call is repeatable: a step that fails, or a crash between a forge call and the database
/// update that records it, is simply done again on the next round. A failure holds up its own task only.
/// </remarks>
public sealed class ForgePublisher(SqliteDatabase database, ILogger<ForgePublisher> logger)
{
    /// <summary>What was last reported on an issue, kept in <c>tasks.issue_reported</c>.</summary>
    private static class Reported
    {
        public const string InProgress = "in-progress";
        public const string Review = "review";

        /// <summary>Back at work on a review, after the task was reported in review.</summary>
        public const string Rework = "rework";
        public const string Failed = "failed";
        public const string Done = "done";
        public const string Cancelled = "cancelled";
        public const string Stopped = "stopped";
    }

    /// <summary>
    /// Opens a pull request for every branch pushed to the forge by a task in review that has none yet, into the
    /// base branch the task was given, and keeps each description linking the issue and the task's
    /// other pull requests as they appear, on whichever forge.
    /// </summary>
    public async Task OpenPullRequestsAsync(ConnectedForge forge, CancellationToken cancellationToken)
    {
        List<ChangeRow> rows;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            rows = (await connection.QueryAsync<ChangeRow>(
                """
                SELECT c.task_id AS TaskId, c.repository AS Repository, c.branch AS Branch,
                       c.pr_number AS PullNumber, c.pr_url AS PullUrl, c.pr_body AS PullBody,
                       r.base_branch AS BaseBranch, t.title AS Title, t.issue_number AS IssueNumber,
                       t.issue_url AS IssueUrl, t.issue_repository AS IssueRepository
                FROM task_changes c
                JOIN tasks t ON t.id = c.task_id
                LEFT JOIN task_repositories r ON r.task_id = c.task_id AND r.repository = c.repository
                WHERE t.status = @inReview
                ORDER BY c.task_id, c.repository
                """,
                new { inReview = SwarmTaskStatus.InReview })).ToList();
        }

        foreach (var task in rows.GroupBy(r => r.TaskId))
        {
            await TryAsync(task.Key, () => OpenPullRequestsAsync(forge, [.. task], cancellationToken), cancellationToken);
        }
    }

    private async Task OpenPullRequestsAsync(ConnectedForge forge, List<ChangeRow> changes, CancellationToken cancellationToken)
    {
        // The other forges' pull requests are theirs to open; they are here to be linked to.
        var own = changes.Join(forge.Repositories, c => c.Repository, r => r.Name, (Row, Repository) => (Row, Repository)).ToList();
        foreach (var (row, repository) in own.Where(c => c.Row.PullNumber is null))
        {
            var body = PullRequestBody(row, changes);
            var pull = await repository.Forge.FindOrCreatePullRequestAsync(
                repository.Project,
                row.Branch,
                row.BaseBranch ?? repository.Catalog.BaseBranch,
                row.Title,
                body,
                cancellationToken);
            (row.PullNumber, row.PullUrl, row.PullBody) = (pull.Number, pull.Url, body);
            await SavePullRequestAsync(row, cancellationToken);
            logger.LogInformation("Task {TaskId}: pull request {Url}.", row.TaskId, pull.Url);
        }

        // Pull requests opened in this round or later ones change what the others should link to.
        foreach (var (row, repository) in own)
        {
            var body = PullRequestBody(row, changes);
            if (body != row.PullBody)
            {
                await repository.Forge.UpdatePullRequestBodyAsync(repository.Project, row.PullNumber!.Value, body, cancellationToken);
                row.PullBody = body;
                await SavePullRequestAsync(row, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Tells each issue where its task stands, by a comment whenever that changes in a way a person
    /// should know of, and closes the issue once the task is done.
    /// </summary>
    public async Task UpdateIssuesAsync(ConnectedForge forge, CancellationToken cancellationToken)
    {
        List<IssueRow> rows;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            rows = (await connection.QueryAsync<IssueRow>(
                """
                SELECT t.id AS TaskId, t.issue_repository AS Repository, t.status AS Status, t.issue_number AS IssueNumber,
                       t.issue_reported AS Reported, t.error AS Error, t.end_status AS EndStatus,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id) AS Changes,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id AND c.pr_number IS NULL) AS ChangesWithoutPullRequest,
                       (SELECT GROUP_CONCAT(c.pr_url, ' ') FROM task_changes c WHERE c.task_id = t.id) AS PullRequestUrls,
                       CASE WHEN t.status = @inReview AND NOT EXISTS (SELECT 1 FROM task_changes c WHERE c.task_id = t.id)
                            THEN (SELECT r.report FROM session_runs r WHERE r.task_id = t.id ORDER BY r.number DESC LIMIT 1) END AS Report
                FROM tasks t
                WHERE t.issue_number IS NOT NULL AND t.status <> @draft AND t.issue_repository IN @repositories
                """,
                new { draft = SwarmTaskStatus.Draft, inReview = SwarmTaskStatus.InReview, repositories = forge.Repositories.Select(r => r.Name) })).ToList();
        }

        foreach (var row in rows)
        {
            // A task stopped on its way to an end is told once it has ended, not as stopped by a person.
            var wanted = Stage(row);
            if (row.EndStatus is null && row.Reported != wanted)
            {
                var repository = forge.Repositories.Single(r => r.Name == row.Repository);
                await TryAsync(row.TaskId, () => UpdateIssueAsync(repository, row, wanted, cancellationToken), cancellationToken);
            }
        }
    }

    private async Task UpdateIssueAsync(ForgeRepository repository, IssueRow row, string wanted, CancellationToken cancellationToken)
    {
        if (wanted == Reported.Done)
        {
            // A pull request outside the issue's repository cannot close it.
            await repository.Issues.CloseIssueAsync(repository.Project, row.IssueNumber, cancellationToken);
        }

        if (Comment(row, wanted) is { } comment)
        {
            await repository.Issues.CommentAsync(repository.Project, row.IssueNumber, comment, cancellationToken);
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE tasks SET issue_reported = @wanted WHERE id = @TaskId",
            new { wanted, row.TaskId });
    }

    private async Task TryAsync(string taskId, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Task {TaskId} could not be shown on its forge; it is tried again on the next round.", taskId);
        }
    }

    /// <summary>
    /// A pull request's description: what closes or concerns the issue, the task's other pull
    /// requests, and the task it comes from.
    /// </summary>
    internal static string PullRequestBody(ChangeRow row, IReadOnlyList<ChangeRow> changes)
    {
        var body = new StringBuilder();
        if (row.IssueNumber is { } issue)
        {
            body.Append(row.IssueRepository == row.Repository ? $"Closes #{issue.ToString(CultureInfo.InvariantCulture)}" : $"Part of {row.IssueUrl}").Append("\n\n");
        }

        var siblings = changes.Where(c => c.Repository != row.Repository && c.PullUrl is not null).ToList();
        if (siblings.Count > 0)
        {
            body.Append("Goes together with:\n");
            foreach (var sibling in siblings)
            {
                body.Append("- ").Append(sibling.Repository).Append(": ").Append(sibling.PullUrl).Append('\n');
            }

            body.Append('\n');
        }

        return body.Append("Opened by AgentSwarm for task `").Append(row.TaskId).Append("`.").ToString();
    }

    private async Task SavePullRequestAsync(ChangeRow row, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE task_changes SET pr_number = @PullNumber, pr_url = @PullUrl, pr_body = @PullBody WHERE task_id = @TaskId AND repository = @Repository",
            row);
    }

    private static string Stage(IssueRow row) => row.Status switch
    {
        SwarmTaskStatus.InReview when row.ChangesWithoutPullRequest == 0 => Reported.Review,
        SwarmTaskStatus.Failed => Reported.Failed,
        SwarmTaskStatus.Done => Reported.Done,
        SwarmTaskStatus.Cancelled => Reported.Cancelled,
        SwarmTaskStatus.Stopped => Reported.Stopped,
        _ when row.Reported is Reported.Review or Reported.Rework => Reported.Rework,
        _ => Reported.InProgress,
    };

    private static string? Comment(IssueRow row, string wanted) => wanted switch
    {
        Reported.Review when row.Changes == 0 => $"The agent changed nothing. Its report, which waits for a person to accept it:\n\n{row.Report}",
        Reported.Review when row.Reported == Reported.Rework => $"Review worked in: {row.PullRequestUrls}",
        Reported.Review => $"Ready for review: {row.PullRequestUrls}",
        Reported.Failed => $"The agent could not finish this: {row.Error}",
        Reported.InProgress when row.Reported is null => $"Taken by AgentSwarm as task `{row.TaskId}`.",
        Reported.Cancelled => $"The task is cancelled. {row.Error}".Trim(),
        Reported.Stopped => "The task was stopped by a person; its work waits on the worker until it is continued, queued again or cancelled.",
        Reported.InProgress when row.Reported == Reported.Stopped => "The task goes on.",
        _ => null,
    };

    private sealed class IssueRow
    {
        public string TaskId { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Status { get; init; } = "";
        public long IssueNumber { get; init; }
        public string? Reported { get; init; }
        public string? Error { get; init; }
        public string? EndStatus { get; init; }
        public long Changes { get; init; }
        public long ChangesWithoutPullRequest { get; init; }
        public string? PullRequestUrls { get; init; }

        /// <summary>The agent's report on a task in review that changed nothing.</summary>
        public string? Report { get; init; }
    }

    /// <summary>A pushed branch of a task in review, with its pull request once there is one.</summary>
    internal sealed class ChangeRow
    {
        public string TaskId { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Branch { get; init; } = "";
        public long? PullNumber { get; set; }
        public string? PullUrl { get; set; }

        /// <summary>The description last written to the pull request.</summary>
        public string? PullBody { get; set; }

        public string? BaseBranch { get; init; }
        public string Title { get; init; } = "";
        public long? IssueNumber { get; init; }
        public string? IssueUrl { get; init; }
        public string? IssueRepository { get; init; }
    }
}
