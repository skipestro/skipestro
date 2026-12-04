using System.Globalization;
using System.Text;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Keeps tasks and forges in step: imports ready issues as tasks, mirrors task states onto issue
/// labels, opens pull requests for pushed branches and acts on their reviews and merges.
/// </summary>
/// <remarks>
/// Every forge call is repeatable: a step that fails, or a crash between a forge call and the database
/// update that records it, is simply done again on the next round.
/// </remarks>
public sealed class ForgeSynchronizer(
    SqliteDatabase database,
    Outbox outbox,
    IForgeRegistry forges,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<ForgeSynchronizer> logger)
{
    private readonly HashSet<string> _labelledProjects = new(StringComparer.Ordinal);

    private IssueLabels Labels => options.Value.Labels;

    /// <summary>
    /// Creates a task for each new ready issue. An issue marked ready again after its task failed or
    /// was cancelled queues that task once more.
    /// </summary>
    public async Task ImportIssuesAsync(CancellationToken cancellationToken)
    {
        foreach (var repository in forges.Repositories)
        {
            if (_labelledProjects.Add(repository.Name))
            {
                await repository.Issues.EnsureLabelsAsync(repository.Project, Labels.All, cancellationToken);
            }

            foreach (var issue in await repository.Issues.FetchReadyAsync(repository.Project, Labels.Ready, cancellationToken))
            {
                await ImportAsync(repository.Name, issue, cancellationToken);
            }
        }
    }

    /// <summary>Puts the label that matches its task's state on each issue, with a comment where useful.</summary>
    public async Task SyncIssuesAsync(CancellationToken cancellationToken)
    {
        List<IssueRow> rows;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            rows = (await connection.QueryAsync<IssueRow>(
                """
                SELECT t.id AS TaskId, t.repository AS Repository, t.status AS Status, t.issue_number AS IssueNumber,
                       t.issue_label AS IssueLabel, t.error AS Error,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id) AS Changes,
                       (SELECT COUNT(*) FROM task_changes c WHERE c.task_id = t.id AND c.pr_number IS NULL) AS ChangesWithoutPullRequest,
                       (SELECT GROUP_CONCAT(c.pr_url, ' ') FROM task_changes c WHERE c.task_id = t.id) AS PullRequestUrls
                FROM tasks t
                WHERE t.issue_number IS NOT NULL
                """)).ToList();
        }

        foreach (var row in rows)
        {
            var wanted = WantedLabel(row);
            if (row.IssueLabel == wanted || forges.Find(row.Repository) is not { } repository)
            {
                continue;
            }

            await repository.Issues.SetAgentLabelAsync(repository.Project, row.IssueNumber, wanted == "" ? null : wanted, Labels.All, cancellationToken);
            if (row.Status == SwarmTaskStatus.Done)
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
                "UPDATE tasks SET issue_label = @wanted WHERE id = @TaskId",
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
    /// Follows the pull requests of tasks in review: all merged ends the task as done, one closed
    /// without merging cancels it, and a new review asking for changes sends the task back to its
    /// worker's session, or to the queue if it has no worker any more.
    /// </summary>
    public async Task CheckPullRequestsAsync(CancellationToken cancellationToken)
    {
        List<ReviewedTaskRow> tasks;
        List<PullRequestRow> pulls;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            tasks = (await connection.QueryAsync<ReviewedTaskRow>(
                """
                SELECT id AS TaskId, worker_id AS WorkerId, review_cursor AS ReviewCursor FROM tasks t
                WHERE status = @inReview
                  AND EXISTS (SELECT 1 FROM task_changes c WHERE c.task_id = t.id)
                  AND NOT EXISTS (SELECT 1 FROM task_changes c WHERE c.task_id = t.id AND c.pr_number IS NULL)
                """,
                new { inReview = SwarmTaskStatus.InReview })).ToList();
            pulls = (await connection.QueryAsync<PullRequestRow>(
                "SELECT task_id AS TaskId, repository AS Repository, pr_number AS Number FROM task_changes WHERE pr_number IS NOT NULL")).ToList();
        }

        foreach (var task in tasks)
        {
            var statuses = new List<(string Repository, PullRequestStatus Status)>();
            foreach (var pull in pulls.Where(p => p.TaskId == task.TaskId))
            {
                if (forges.Find(pull.Repository) is { } repository)
                {
                    statuses.Add((pull.Repository, await repository.Forge.GetPullRequestAsync(repository.Project, pull.Number, cancellationToken)));
                }
            }

            if (statuses.Count == 0)
            {
                continue;
            }

            if (statuses.All(s => s.Status.State == PullRequestState.Merged))
            {
                await EndAsync(task, SwarmTaskStatus.Done, cancellationToken);
            }
            else if (statuses.Any(s => s.Status.State == PullRequestState.ClosedWithoutMerge))
            {
                await EndAsync(task, SwarmTaskStatus.Cancelled, cancellationToken, CancelReason(statuses));
            }
            else if (statuses
                .SelectMany(s => s.Status.ChangeRequests.Select(r => new RepositoryReview(s.Repository, r)))
                .Where(r => r.Review.ReviewId > task.ReviewCursor)
                .OrderBy(r => r.Review.ReviewId)
                .ToList() is { Count: > 0 } requests)
            {
                await SendBackAsync(task, requests, statuses.Count > 1, cancellationToken);
            }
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
                INSERT INTO tasks (id, repository, workspace, title, description, status, issue_number, issue_url, created_at, updated_at)
                VALUES (@id, @repository, @workspace, @Title, @description, @queued, @Number, @Url, @now, @now)
                ON CONFLICT (repository, issue_number) WHERE issue_number IS NOT NULL DO NOTHING
                """,
                new
                {
                    id,
                    repository,
                    workspace = target.Workspace,
                    issue.Title,
                    description = $"{issue.Body.Trim()}\n\nIssue: {issue.Url}".Trim(),
                    queued = SwarmTaskStatus.Queued,
                    issue.Number,
                    issue.Url,
                    now,
                },
                transaction);
            if (created > 0)
            {
                await TaskStore.AddRepositoriesAsync(transaction, id, target);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (created > 0)
        {
            logger.LogInformation("Imported issue {Url} as a task.", issue.Url);
            return;
        }

        // The issue is marked ready again. A task that ended badly starts over; an active one only
        // gets its label put back, which takes the ready label off.
        var requeued = await connection.ExecuteAsync(
            """
            UPDATE tasks
            SET status = @queued, worker_id = NULL, session_id = NULL, error = NULL, review_cursor = 0,
                pending_message = NULL, issue_label = NULL, updated_at = @now
            WHERE repository = @repository AND issue_number = @Number AND status IN (@failed, @cancelled)
            """,
            new { queued = SwarmTaskStatus.Queued, failed = SwarmTaskStatus.Failed, cancelled = SwarmTaskStatus.Cancelled, repository, issue.Number, now });
        if (requeued > 0)
        {
            await connection.ExecuteAsync(
                "DELETE FROM task_changes WHERE task_id = (SELECT id FROM tasks WHERE repository = @repository AND issue_number = @Number)",
                new { repository, issue.Number });
            logger.LogInformation("Issue {Url} is ready again; its task is queued once more.", issue.Url);
            return;
        }

        await connection.ExecuteAsync(
            "UPDATE tasks SET issue_label = NULL WHERE repository = @repository AND issue_number = @Number",
            new { repository, issue.Number });
    }

    /// <summary>
    /// The members an issue asks for through its member labels. Labels naming no member of the
    /// issue's workspace are left out, so that a stray label does not keep the issue from being taken.
    /// </summary>
    private List<string> MembersOf(string repository, SourceIssue issue)
    {
        var prefix = Labels.MemberPrefix;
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

    private async Task EndAsync(ReviewedTaskRow task, string status, CancellationToken cancellationToken, string? reason = null)
    {
        await InTransactionAsync(
            async tx =>
            {
                await tx.Connection!.ExecuteAsync(
                    "UPDATE tasks SET status = @status, error = @reason, updated_at = @now WHERE id = @TaskId",
                    new { status, reason, now = Now(), task.TaskId },
                    tx);
                if (task.WorkerId is not null)
                {
                    await outbox.EnqueueAsync(tx, Subjects.WorkerCommands(task.WorkerId), MessageTypes.ReleaseTask, task.TaskId, new ReleaseTask(task.TaskId));
                }
            },
            cancellationToken);
        logger.LogInformation("Task {TaskId} is {Status}.", task.TaskId, status);
    }

    private async Task SendBackAsync(ReviewedTaskRow task, IReadOnlyList<RepositoryReview> requests, bool namesRepositories, CancellationToken cancellationToken)
    {
        var message = ReviewMessage(requests, namesRepositories);
        var cursor = requests.Max(r => r.Review.ReviewId);
        await InTransactionAsync(
            async tx =>
            {
                if (task.WorkerId is null)
                {
                    await tx.Connection!.ExecuteAsync(
                        """
                        UPDATE tasks SET status = @queued, pending_message = @message, review_cursor = @cursor, updated_at = @now
                        WHERE id = @TaskId
                        """,
                        new { queued = SwarmTaskStatus.Queued, message, cursor, now = Now(), task.TaskId },
                        tx);
                    return;
                }

                await tx.Connection!.ExecuteAsync(
                    "UPDATE tasks SET status = @assigned, review_cursor = @cursor, updated_at = @now WHERE id = @TaskId",
                    new { assigned = SwarmTaskStatus.Assigned, cursor, now = Now(), task.TaskId },
                    tx);
                await outbox.EnqueueAsync(tx, Subjects.WorkerCommands(task.WorkerId), MessageTypes.ContinueTask, task.TaskId, new ContinueTask(task.TaskId, message));
            },
            cancellationToken);
        logger.LogInformation("Task {TaskId} goes back to work on a review.", task.TaskId);
    }

    private string WantedLabel(IssueRow row) => row.Status switch
    {
        SwarmTaskStatus.InReview when row.Changes > 0 && row.ChangesWithoutPullRequest == 0 => Labels.Review,
        SwarmTaskStatus.Failed => Labels.Failed,
        SwarmTaskStatus.Done or SwarmTaskStatus.Cancelled => "",
        _ => Labels.InProgress,
    };

    private string? Comment(IssueRow row, string wanted)
    {
        if (wanted == Labels.Review)
        {
            return $"Ready for review: {row.PullRequestUrls}";
        }

        if (wanted == Labels.Failed)
        {
            return $"The agent could not finish this: {row.Error}";
        }

        if (wanted == Labels.InProgress && row.IssueLabel is null)
        {
            return $"Taken by AgentSwarm as task `{row.TaskId}`.";
        }

        return row.Status == SwarmTaskStatus.Cancelled ? $"The task is cancelled. {row.Error}".Trim() : null;
    }

    private async Task InTransactionAsync(Func<System.Data.IDbTransaction, Task> work, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await work(transaction);
        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
    }

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    private sealed class IssueRow
    {
        public string TaskId { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Status { get; init; } = "";
        public long IssueNumber { get; init; }
        public string? IssueLabel { get; init; }
        public string? Error { get; init; }
        public long Changes { get; init; }
        public long ChangesWithoutPullRequest { get; init; }
        public string? PullRequestUrls { get; init; }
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
        public string? WorkerId { get; init; }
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
