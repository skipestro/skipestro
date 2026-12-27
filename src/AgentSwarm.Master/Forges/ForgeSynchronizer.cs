using System.Globalization;
using System.Text;
using AgentSwarm.Contracts;
using AgentSwarm.Forges;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Keeps tasks and forges in step: imports issues assigned to the master's forge user as tasks and free ones as drafts,
/// reports on them by comments, opens pull requests for pushed branches and acts on their reviews
/// and merges. A task's state lives in the master's database only.
/// </summary>
/// <remarks>
/// Every forge call is repeatable: a step that fails, or a crash between a forge call and the database
/// update that records it, is simply done again on the next round.
/// </remarks>
public sealed class ForgeSynchronizer(
    SqliteDatabase database,
    IForgeRegistry forges,
    TaskControl control,
    TaskDrafts drafts,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<ForgeSynchronizer> logger)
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

    /// <summary>The states of a task that has ended for good, which the forge no longer changes.</summary>
    private static readonly string[] Ended = [SwarmTaskStatus.Done, SwarmTaskStatus.Cancelled];

    /// <summary>
    /// Creates a task for each assigned issue that has none yet, and cancels the task of an issue that was
    /// closed or taken off the master's user. An issue whose task ended stays with it: a failed or cancelled
    /// task is started again from the master, not from the issue. An issue nobody is assigned to is kept as a draft,
    /// which is queued once the issue is the master's and dropped once it is a person's or closed.
    /// </summary>
    public async Task ImportIssuesAsync(CancellationToken cancellationToken)
    {
        foreach (var repository in forges.Repositories)
        {
            var open = await repository.Issues.FetchOpenAsync(repository.Project, cancellationToken);
            foreach (var issue in open)
            {
                switch (issue.Assignee)
                {
                    case IssueAssignee.Master:
                        await ImportAsync(repository.Name, issue, cancellationToken);
                        break;
                    case IssueAssignee.Nobody:
                        await TrackAsync(repository.Name, issue, cancellationToken);
                        break;
                }
            }

            await FollowDraftsAsync(repository, IssuesOf(open, IssueAssignee.Nobody), cancellationToken);
            await FollowIssuesAsync(repository, IssuesOf(open, IssueAssignee.Master), cancellationToken);
        }
    }

    private static HashSet<long> IssuesOf(IReadOnlyList<SourceIssue> issues, IssueAssignee assignee) =>
        issues.Where(i => i.Assignee == assignee).Select(i => i.Number).ToHashSet();

    private Task TrackAsync(string repository, SourceIssue issue, CancellationToken cancellationToken) =>
        drafts.TrackIssueAsync(repository, issue, ModelOf(issue), MembersOf(repository, issue), RequirementsOf(issue), cancellationToken);

    /// <summary>
    /// Drops the drafts of issues that are missing from <paramref name="free"/>, each asked for on its own as in
    /// <see cref="FollowIssuesAsync"/>.
    /// </summary>
    private async Task FollowDraftsAsync(ForgeRepository repository, HashSet<long> free, CancellationToken cancellationToken)
    {
        foreach (var number in (await drafts.IssuesAsync(repository.Name, cancellationToken)).Where(n => !free.Contains(n)))
        {
            if (await repository.Issues.GetIssueAsync(repository.Project, number, cancellationToken)
                is null or { Open: false } or { Assignee: IssueAssignee.SomeoneElse })
            {
                await drafts.DropIssueAsync(repository.Name, number, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Ends the tasks of the repository's issues that are missing from <paramref name="assigned"/>. Each is asked
    /// for on its own, which gives the reason and keeps a list the forge got wrong from cancelling every task. The
    /// pull requests come first: merging one that closes the issue must leave the task done, not cancelled.
    /// </summary>
    private async Task FollowIssuesAsync(ForgeRepository repository, HashSet<long> assigned, CancellationToken cancellationToken)
    {
        List<(string TaskId, long IssueNumber)> tasks;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            tasks = (await connection.QueryAsync<(string, long)>(
                """
                SELECT id, issue_number FROM tasks
                WHERE repository = @name AND issue_number IS NOT NULL AND status NOT IN @passedOver
                """,
                new { name = repository.Name, passedOver = (string[])[.. Ended, SwarmTaskStatus.Draft] })).ToList();
        }

        foreach (var (taskId, number) in tasks.Where(t => !assigned.Contains(t.IssueNumber)))
        {
            var reason = await repository.Issues.GetIssueAsync(repository.Project, number, cancellationToken) switch
            {
                null => "The issue was deleted.",
                { Open: false } => "The issue was closed.",
                { Assignee: not IssueAssignee.Master } => "The issue is no longer assigned to AgentSwarm.",
                _ => null,
            };
            if (reason is null)
            {
                continue;
            }

            await CheckPullRequestsAsync(taskId, cancellationToken);
            await EndAsync(taskId, SwarmTaskStatus.Cancelled, reason, cancellationToken);
        }
    }

    /// <summary>
    /// Tells each issue where its task stands, by a comment whenever that changes in a way a person
    /// should know of, and closes the issue once the task is done.
    /// </summary>
    public async Task SyncIssuesAsync(CancellationToken cancellationToken)
    {
        List<IssueRow> rows;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            rows = (await connection.QueryAsync<IssueRow>(
                """
                SELECT t.id AS TaskId, t.repository AS Repository, t.status AS Status, t.issue_number AS IssueNumber,
                       t.issue_reported AS Reported, t.error AS Error, t.end_status AS EndStatus,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id) AS Changes,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id AND c.pr_number IS NULL) AS ChangesWithoutPullRequest,
                       (SELECT GROUP_CONCAT(c.pr_url, ' ') FROM task_changes c WHERE c.task_id = t.id) AS PullRequestUrls,
                       CASE WHEN t.status = @inReview AND NOT EXISTS (SELECT 1 FROM task_changes c WHERE c.task_id = t.id)
                            THEN (SELECT r.report FROM task_runs r WHERE r.task_id = t.id ORDER BY r.number DESC LIMIT 1) END AS Report
                FROM tasks t
                WHERE t.issue_number IS NOT NULL AND t.status <> @draft
                """,
                new { draft = SwarmTaskStatus.Draft, inReview = SwarmTaskStatus.InReview })).ToList();
        }

        foreach (var row in rows)
        {
            // A task stopped on its way to an end is told once it has ended, not as stopped by a person.
            var wanted = Stage(row);
            if (row.EndStatus is not null || row.Reported == wanted || forges.Find(row.Repository) is not { } repository)
            {
                continue;
            }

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
    }

    /// <summary>
    /// Opens a pull request for every pushed branch of a task in review that has none yet, into the
    /// base branch the task was given, and keeps each description linking the issue and the task's
    /// other pull requests as they appear.
    /// </summary>
    public async Task OpenPullRequestsAsync(CancellationToken cancellationToken)
    {
        List<ChangeRow> rows;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            rows = (await connection.QueryAsync<ChangeRow>(
                """
                SELECT c.task_id AS TaskId, c.repository AS Repository, c.branch AS Branch,
                       c.pr_number AS PullNumber, c.pr_url AS PullUrl, c.pr_body AS PullBody,
                       r.base_branch AS BaseBranch, t.title AS Title, t.issue_number AS IssueNumber,
                       t.issue_url AS IssueUrl, t.repository AS TaskRepository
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
            var changes = task.ToList();
            foreach (var row in changes)
            {
                if (forges.Find(row.Repository) is not { } repository)
                {
                    logger.LogWarning("Task {TaskId} pushed to {Repository}, which is on no forge; no pull request.", row.TaskId, row.Repository);
                    continue;
                }

                if (row.PullNumber is null)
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
            }

            // Pull requests opened in this round or later ones change what the others should link to.
            foreach (var row in changes.Where(c => c.PullNumber is not null))
            {
                var body = PullRequestBody(row, changes);
                if (body != row.PullBody && forges.Find(row.Repository) is { } repository)
                {
                    await repository.Forge.UpdatePullRequestBodyAsync(repository.Project, row.PullNumber!.Value, body, cancellationToken);
                    row.PullBody = body;
                    await SavePullRequestAsync(row, cancellationToken);
                }
            }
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
            body.Append(row.TaskRepository == row.Repository ? $"Closes #{issue.ToString(CultureInfo.InvariantCulture)}" : $"Part of {row.IssueUrl}").Append("\n\n");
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

    /// <summary>
    /// Follows the pull requests of every task that has not ended: all merged ends the task as done, one
    /// closed without merging cancels it, a running session stopped first (<see cref="TaskControl.EndFromForgeAsync"/>).
    /// For a task in review, a new review asking for changes sends it back to its worker's session, or to the
    /// queue if it has no worker any more.
    /// </summary>
    public Task CheckPullRequestsAsync(CancellationToken cancellationToken) => CheckPullRequestsAsync(null, cancellationToken);

    /// <summary>Checks the pull requests of one task, or of every task that has not ended.</summary>
    private async Task CheckPullRequestsAsync(string? taskId, CancellationToken cancellationToken)
    {
        List<ReviewedTaskRow> tasks;
        List<PullRequestRow> pulls;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            tasks = (await connection.QueryAsync<ReviewedTaskRow>(
                """
                SELECT id AS TaskId, status AS Status, review_cursor AS ReviewCursor,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id AND c.pr_number IS NULL) AS ChangesWithoutPullRequest
                FROM tasks t
                WHERE status NOT IN @ended AND (@taskId IS NULL OR id = @taskId)
                  AND EXISTS (SELECT 1 FROM task_changes c WHERE c.task_id = t.id AND c.pr_number IS NOT NULL)
                """,
                new { ended = Ended, taskId })).ToList();
            pulls = (await connection.QueryAsync<PullRequestRow>(
                """
                SELECT task_id AS TaskId, repository AS Repository, pr_number AS Number FROM task_changes
                WHERE pr_number IS NOT NULL AND (@taskId IS NULL OR task_id = @taskId)
                """,
                new { taskId })).ToList();
        }

        foreach (var task in tasks)
        {
            await CheckPullRequestsAsync(task, pulls.Where(p => p.TaskId == task.TaskId), cancellationToken);
        }
    }

    private async Task CheckPullRequestsAsync(ReviewedTaskRow task, IEnumerable<PullRequestRow> pulls, CancellationToken cancellationToken)
    {
        var statuses = new List<(string Repository, PullRequestStatus Status)>();
        foreach (var pull in pulls)
        {
            if (forges.Find(pull.Repository) is { } repository)
            {
                statuses.Add((pull.Repository, await repository.Forge.GetPullRequestAsync(repository.Project, pull.Number, cancellationToken)));
            }
        }

        if (statuses.Count == 0)
        {
            return;
        }

        // A pushed change still waiting for its pull request is not merged yet.
        if (task.ChangesWithoutPullRequest == 0 && statuses.All(s => s.Status.State == PullRequestState.Merged))
        {
            await EndAsync(task.TaskId, SwarmTaskStatus.Done, AllMerged, cancellationToken);
        }
        else if (statuses.Any(s => s.Status.State == PullRequestState.ClosedWithoutMerge))
        {
            await EndAsync(task.TaskId, SwarmTaskStatus.Cancelled, CancelReason(statuses), cancellationToken);
        }
        else if (task.Status == SwarmTaskStatus.InReview && task.ChangesWithoutPullRequest == 0 && statuses
            .SelectMany(s => s.Status.ChangeRequests.Select(r => new RepositoryReview(s.Repository, r)))
            .Where(r => r.Review.ReviewId > task.ReviewCursor)
            .OrderBy(r => r.Review.ReviewId)
            .ToList() is { Count: > 0 } requests)
        {
            await SendBackAsync(task, requests, statuses.Count > 1, cancellationToken);
        }
    }

    /// <summary>
    /// The message a session resumes with after reviews asked for changes; for a task with pull
    /// requests in several repositories the reviews are grouped by repository.
    /// </summary>
    public static string ReviewMessage(IReadOnlyList<RepositoryReview> requests, bool namesRepositories = false)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var text = new StringBuilder(namesRepositories
            ? "Reviewers asked for changes in the pull requests of this task. Work them in, commit in each repository you change and stop."
            : "A reviewer asked for changes in the pull request. Work them in, commit and stop.");
        foreach (var group in requests.GroupBy(r => r.Repository, StringComparer.Ordinal))
        {
            if (namesRepositories)
            {
                text.Append("\n\nIn ").Append(group.Key).Append(':');
            }

            AppendReviews(text, group.Select(r => r.Review));
        }

        return text.ToString();
    }

    private static void AppendReviews(StringBuilder text, IEnumerable<ChangesRequested> requests)
    {
        foreach (var request in requests)
        {
            if (!string.IsNullOrWhiteSpace(request.Body))
            {
                text.Append("\n\n").Append(request.Body.Trim());
            }

            foreach (var comment in request.Comments)
            {
                text.Append("\n\n- ").Append(comment.Path);
                if (comment.Line is { } line)
                {
                    text.Append(':').Append(line);
                }

                text.Append(": ").Append(comment.Body.Trim());
            }
        }
    }

    /// <summary>Why a task was cancelled: which pull requests were closed, and which were merged already.</summary>
    private static string CancelReason(IReadOnlyList<(string Repository, PullRequestStatus Status)> statuses)
    {
        string Of(PullRequestState state) => string.Join(", ", statuses.Where(s => s.Status.State == state).Select(s => s.Repository).Order(StringComparer.Ordinal));
        var reason = $"Closed without merging: {Of(PullRequestState.ClosedWithoutMerge)}.";
        var merged = Of(PullRequestState.Merged);
        return merged.Length > 0 ? $"{reason} Already merged: {merged}." : reason;
    }

    private async Task ImportAsync(string repository, SourceIssue issue, CancellationToken cancellationToken)
    {
        if (await drafts.FindForIssueAsync(repository, issue.Number, cancellationToken) is { } draft)
        {
            await TrackAsync(repository, issue, cancellationToken);
            var result = await drafts.QueueAsync(draft, null, cancellationToken);
            if (result.Outcome == ControlOutcome.Refused)
            {
                logger.LogWarning("The draft of issue {Url} is not queued: {Errors}", issue.Url, string.Join(" ", result.Errors.SelectMany(e => e.Value)));
            }

            return;
        }

        var now = Now();
        await using var connection = await database.OpenAsync(cancellationToken);
        var (target, errors) = TaskTargets.Resolve(options.Value, repository, MembersOf(repository, issue));
        if (target is null)
        {
            logger.LogWarning("Issue {Url} is not imported: {Errors}", issue.Url, string.Join(" ", errors));
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        int created;
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            created = await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, workspace, title, description, status, model, requires, issue_number, issue_url, created_at, updated_at)
                VALUES (@id, @repository, @workspace, @Title, @description, @queued, @model, @requires, @Number, @Url, @now, @now)
                ON CONFLICT (repository, issue_number) WHERE issue_number IS NOT NULL DO NOTHING
                """,
                new
                {
                    id,
                    repository,
                    workspace = target.Workspace,
                    issue.Title,
                    description = TaskDrafts.DescriptionOf(issue.Body, issue.Url),
                    queued = SwarmTaskStatus.Queued,
                    model = ModelOf(issue),
                    requires = TaskRequirements.ToJson(RequirementsOf(issue)),
                    issue.Number,
                    issue.Url,
                    now,
                },
                transaction);
            if (created > 0)
            {
                var (named, _) = await TaskStore.NameBranchesAsync(connection, transaction, id, target, options.Value, issue.Title, issue.Number);
                await TaskStore.AddRepositoriesAsync(transaction, id, named, timeProvider.GetUtcNow());
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (created > 0)
        {
            logger.LogInformation("Imported issue {Url} as a task.", issue.Url);
        }
    }

    /// <summary>
    /// The model an issue asks for through a model label, or null for the default. Of several, the
    /// first by name wins.
    /// </summary>
    private string? ModelOf(SourceIssue issue)
    {
        var prefix = options.Value.ModelLabelPrefix;
        var models = (issue.Labels ?? [])
            .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal) && l.Length > prefix.Length)
            .Select(l => l[prefix.Length..].Trim())
            .Order(StringComparer.Ordinal)
            .ToList();
        if (models.Count > 1)
        {
            logger.LogWarning("Issue {Url} names several models; it runs on {Model}.", issue.Url, models[0]);
        }

        return models.FirstOrDefault();
    }

    /// <summary>
    /// The components an issue asks for through its requirement labels. One that no component can be called is kept: its task waits and
    /// says for what, where without it the task would run on a worker that does not suit it.
    /// </summary>
    private IReadOnlyList<string> RequirementsOf(SourceIssue issue)
    {
        var prefix = options.Value.RequirementLabelPrefix;
        return TaskRequirements.Of((issue.Labels ?? [])
            .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => l[prefix.Length..]));
    }

    /// <summary>
    /// The members an issue asks for through its member labels. Labels naming no member of the
    /// issue's workspace are left out, so that a stray label does not keep the issue from being taken.
    /// </summary>
    private List<string> MembersOf(string repository, SourceIssue issue)
    {
        var prefix = options.Value.MemberLabelPrefix;
        var requested = (issue.Labels ?? [])
            .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => l[prefix.Length..])
            .ToList();
        var members = TaskTargets.HomeWorkspace(options.Value, repository) is { } home && options.Value.Workspaces.TryGetValue(home, out var workspace)
            ? requested.Where(workspace.Members.ContainsKey).ToList()
            : [];
        if (members.Count < requested.Count)
        {
            logger.LogWarning("Issue {Url} names repositories outside its workspace; ignored: {Labels}", issue.Url, string.Join(", ", requested.Except(members)));
        }

        return members;
    }

    /// <summary>What a task that ended with all its pull requests merged records.</summary>
    internal const string AllMerged = "All pull requests were merged.";

    private async Task EndAsync(string taskId, string status, string reason, CancellationToken cancellationToken)
    {
        if (await control.EndFromForgeAsync(taskId, status, reason, cancellationToken))
        {
            logger.LogInformation("Task {TaskId} is {Status}: {Reason}", taskId, status, reason);
        }
    }

    private async Task SendBackAsync(ReviewedTaskRow task, IReadOnlyList<RepositoryReview> requests, bool namesRepositories, CancellationToken cancellationToken)
    {
        var message = ReviewMessage(requests, namesRepositories);
        var cursor = requests.Max(r => r.Review.ReviewId);
        if (await control.SendBackAsync(task.TaskId, message, cursor, cancellationToken) == ControlOutcome.Done)
        {
            logger.LogInformation("Task {TaskId} goes back to work on a review.", task.TaskId);
        }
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

    private string Now() => timeProvider.GetUtcNow().ToString("O");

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
        public string TaskRepository { get; init; } = "";
    }

    private sealed class ReviewedTaskRow
    {
        public string TaskId { get; init; } = "";
        public string Status { get; init; } = "";
        public long ChangesWithoutPullRequest { get; init; }
        public long ReviewCursor { get; init; }
    }

    private sealed class PullRequestRow
    {
        public string TaskId { get; init; } = "";
        public string Repository { get; init; } = "";
        public long Number { get; init; }
    }
}

/// <summary>A review asking for changes, with the repository of its pull request.</summary>
public sealed record RepositoryReview(string Repository, ChangesRequested Review);

/// <summary>Runs the <see cref="ForgeSynchronizer"/>: forge work often, polling at its own intervals.</summary>
public sealed class ForgeSyncService(
    ForgeSynchronizer synchronizer,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<ForgeSyncService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var lastImport = DateTimeOffset.MinValue;
        var lastCheck = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(settings.ForgeSyncInterval, timeProvider);
        do
        {
            var now = timeProvider.GetUtcNow();
            if (now - lastImport >= settings.IssuePollInterval)
            {
                lastImport = now;
                await StepAsync("Importing issues", synchronizer.ImportIssuesAsync, stoppingToken);
            }

            await StepAsync("Opening pull requests", synchronizer.OpenPullRequestsAsync, stoppingToken);
            if (now - lastCheck >= settings.PullRequestPollInterval)
            {
                lastCheck = now;
                await StepAsync("Checking pull requests", synchronizer.CheckPullRequestsAsync, stoppingToken);
            }

            await StepAsync("Updating issues", synchronizer.SyncIssuesAsync, stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task StepAsync(string name, Func<CancellationToken, Task> step, CancellationToken stoppingToken)
    {
        try
        {
            await step(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "{Step} failed; it is tried again on the next round.", name);
        }
    }
}
