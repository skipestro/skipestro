using System.Text;
using AgentSwarm.Forges;
using AgentSwarm.Master.Catalog;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Makes of what a forge looks like what it means for the tasks: issues assigned to the master's forge user become tasks
/// and free ones drafts, and reviews, merges and closed issues move the tasks on.
/// </summary>
/// <remarks>
/// An observation says how things stood a moment ago and may come again, so whatever ends a task or sends it back is
/// asked of the forge once more. What fails is logged and left to the next observation, one issue or task at a time.
/// </remarks>
public sealed class ForgeObserver(
    SqliteDatabase database,
    IForgeRegistry forges,
    TaskControl control,
    TaskDrafts drafts,
    ICatalog catalog,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<ForgeObserver> logger)
{
    /// <summary>The states of a task that has ended for good, which the forge no longer changes.</summary>
    internal static readonly string[] Ended = [SwarmTaskStatus.Done, SwarmTaskStatus.Cancelled];

    public async Task HandleAsync(ConnectedForge forge, ForgeObservation observation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(forge);
        ArgumentNullException.ThrowIfNull(observation);
        foreach (var repository in forge.Repositories.Where(r => r.Project == observation.Project))
        {
            switch (observation)
            {
                case OpenIssues open:
                    await ImportIssuesAsync(repository, open.Issues, cancellationToken);
                    break;
                case ObservedPullRequest pull:
                    await CheckPullRequestAsync(repository, pull, cancellationToken);
                    break;
            }
        }
    }

    /// <summary>
    /// Creates a task for each assigned issue that has none yet, and cancels the task of an issue that was
    /// closed or taken off the master's user. An issue whose task ended stays with it: a failed or cancelled
    /// task is started again from the master, not from the issue. An issue nobody is assigned to is kept as a draft,
    /// which is queued once the issue is the master's and dropped once it is a person's or closed.
    /// </summary>
    private async Task ImportIssuesAsync(ForgeRepository repository, IReadOnlyList<SourceIssue> open, CancellationToken cancellationToken)
    {
        foreach (var issue in open)
        {
            await TryAsync(
                $"issue {issue.Url}",
                () => issue.Assignee switch
                {
                    IssueAssignee.Master => ImportAsync(repository, issue, cancellationToken),
                    IssueAssignee.Nobody => TrackAsync(repository.Name, issue, TargetOf(repository.Name, issue), cancellationToken),
                    _ => Task.CompletedTask,
                },
                cancellationToken);
        }

        await FollowDraftsAsync(repository, IssuesOf(open, IssueAssignee.Nobody), cancellationToken);
        await FollowIssuesAsync(repository, IssuesOf(open, IssueAssignee.Master), cancellationToken);
    }

    /// <summary>Does one piece of work; a failure is logged and keeps nothing else from being done.</summary>
    private async Task TryAsync(string what, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Following {What} failed; it is tried again when the forge is next looked at.", what);
        }
    }

    private static HashSet<long> IssuesOf(IReadOnlyList<SourceIssue> issues, IssueAssignee assignee) =>
        issues.Where(i => i.Assignee == assignee).Select(i => i.Number).ToHashSet();

    private Task TrackAsync(string repository, SourceIssue issue, IssueTarget target, CancellationToken cancellationToken) =>
        drafts.TrackIssueAsync(repository, issue, target, ModelOf(issue), RequirementsOf(issue), cancellationToken);

    /// <summary>
    /// Drops the drafts of issues that are missing from <paramref name="free"/>, each asked for on its own as in
    /// <see cref="FollowIssuesAsync"/>.
    /// </summary>
    private async Task FollowDraftsAsync(ForgeRepository repository, HashSet<long> free, CancellationToken cancellationToken)
    {
        foreach (var number in (await drafts.IssuesAsync(repository.Name, cancellationToken)).Where(n => !free.Contains(n)))
        {
            await TryAsync(
                $"issue {number} of {repository.Name}",
                async () =>
                {
                    if (await repository.Issues.GetIssueAsync(repository.Project, number, cancellationToken)
                        is null or { Open: false } or { Assignee: IssueAssignee.SomeoneElse })
                    {
                        await drafts.DropIssueAsync(repository.Name, number, cancellationToken);
                    }
                },
                cancellationToken);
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
                WHERE issue_repository = @name AND issue_number IS NOT NULL AND status NOT IN @passedOver
                """,
                new { name = repository.Name, passedOver = (string[])[.. Ended, SwarmTaskStatus.Draft] })).ToList();
        }

        foreach (var (taskId, number) in tasks.Where(t => !assigned.Contains(t.IssueNumber)))
        {
            await TryAsync($"issue {number} of {repository.Name}", () => FollowIssueAsync(repository, taskId, number, cancellationToken), cancellationToken);
        }
    }

    private async Task FollowIssueAsync(ForgeRepository repository, string taskId, long number, CancellationToken cancellationToken)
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
            return;
        }

        await CheckPullRequestsAsync(taskId, cancellationToken);
        await EndAsync(taskId, SwarmTaskStatus.Cancelled, reason, cancellationToken);
    }

    /// <summary>
    /// Checks the tasks of an observed pull request that is merged, closed or has a new review asking for changes. An open
    /// one without such a review can move no task on, and asking for the task's others would be for nothing.
    /// </summary>
    private async Task CheckPullRequestAsync(ForgeRepository repository, ObservedPullRequest pull, CancellationToken cancellationToken)
    {
        var tasks = new List<(string TaskId, bool NewReview)>();
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            var ids = await connection.QueryAsync<string>(
                """
                SELECT c.task_id FROM task_changes c JOIN tasks t ON t.id = c.task_id
                WHERE c.repository = @Name AND c.pr_number = @Number AND t.status NOT IN @ended
                """,
                new { repository.Name, pull.Number, ended = Ended });
            foreach (var id in ids)
            {
                var given = await SessionReviews.OfLastSessionAsync(connection, id);
                tasks.Add((id, pull.Status.ChangeRequests.Any(r => !IsGiven(given, repository.Name, r))));
            }
        }

        foreach (var (taskId, newReview) in tasks)
        {
            if (pull.Status.State != PullRequestState.Open || newReview)
            {
                await TryAsync($"the pull requests of task {taskId}", () => CheckPullRequestsAsync(taskId, cancellationToken), cancellationToken);
            }
        }
    }

    /// <summary>
    /// Asks for all pull requests of a task, which may be on several forges, and decides by them: all merged ends the task
    /// as done, one closed without merging cancels it, a running session stopped first
    /// (<see cref="TaskControl.EndFromForgeAsync"/>). For a task in review, a new or edited review asking for changes sends it back
    /// to its worker's session, or to the queue if it has no worker any more: then with every such review, as the next session
    /// knows none. If one of the forges fails, nothing is decided.
    /// </summary>
    private async Task CheckPullRequestsAsync(string taskId, CancellationToken cancellationToken)
    {
        string? taskStatus;
        bool hasSession;
        List<PullRequestRow> pulls;
        IReadOnlyDictionary<(string Repository, long ReviewId), string> given;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            taskStatus = await connection.QuerySingleOrDefaultAsync<string>(
                "SELECT status FROM tasks WHERE id = @taskId AND status NOT IN @ended",
                new { taskId, ended = Ended });
            pulls = (await connection.QueryAsync<PullRequestRow>(
                "SELECT repository AS Repository, pr_number AS Number FROM task_changes WHERE task_id = @taskId ORDER BY repository",
                new { taskId })).ToList();
            hasSession = await connection.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM task_sessions WHERE task_id = @taskId AND ended_at IS NULL)", new { taskId });
            given = await SessionReviews.OfLastSessionAsync(connection, taskId);
        }

        if (taskStatus is null)
        {
            return;
        }

        var statuses = new List<(PullRequestRow Pull, PullRequestStatus Status)>();
        foreach (var pull in pulls)
        {
            if (pull.Number is { } number && forges.Find(pull.Repository) is { } repository)
            {
                statuses.Add((pull, await repository.Forge.GetPullRequestAsync(repository.Project, number, cancellationToken)));
            }
        }

        if (statuses.Count == 0)
        {
            return;
        }

        // A pushed change still waiting for its pull request is not merged yet.
        var allOpened = pulls.All(p => p.Number is not null);
        if (allOpened && statuses.All(s => s.Status.State == PullRequestState.Merged))
        {
            await EndAsync(taskId, SwarmTaskStatus.Done, AllMerged, cancellationToken);
        }
        else if (statuses.Any(s => s.Status.State == PullRequestState.ClosedWithoutMerge))
        {
            await EndAsync(taskId, SwarmTaskStatus.Cancelled, CancelReason([.. statuses.Select(s => (s.Pull.Repository, s.Status))]), cancellationToken);
        }
        else if (allOpened && taskStatus == SwarmTaskStatus.InReview)
        {
            var all = statuses.SelectMany(s => s.Status.ChangeRequests.Select(r => new RepositoryReview(s.Pull.Repository, r))).ToList();
            var fresh = all.Where(r => !IsGiven(given, r.Repository, r.Review)).ToList();
            if (fresh.Count > 0)
            {
                var requests = hasSession ? fresh.ConvertAll(r => r with { Edited = given.ContainsKey((r.Repository, r.Review.ReviewId)) }) : all;
                await SendBackAsync(taskId, requests, statuses.Count > 1, cancellationToken);
            }
        }
    }

    /// <summary>Whether the session was given the review as it reads now.</summary>
    private static bool IsGiven(IReadOnlyDictionary<(string Repository, long ReviewId), string> given, string repository, ChangesRequested review) =>
        given.TryGetValue((repository, review.ReviewId), out var hash) && hash == GivenReview.Of(repository, review).ContentHash;

    // Heads a review the session was given before, in other words.
    internal const string EditedReview = "You were given the following review before, and its reviewer has edited it since. It now reads:";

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

            AppendReviews(text, group);
        }

        return text.ToString();
    }

    private static void AppendReviews(StringBuilder text, IEnumerable<RepositoryReview> requests)
    {
        foreach (var (_, request, edited) in requests)
        {
            if (edited)
            {
                text.Append("\n\n").Append(EditedReview);
            }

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

    /// <summary>
    /// Queues a task for an issue that is the master's. One whose labels pick no target stays a draft, and the issue is
    /// told why, once for every reason.
    /// </summary>
    private async Task ImportAsync(ForgeRepository onForge, SourceIssue issue, CancellationToken cancellationToken)
    {
        var repository = onForge.Name;
        var chosen = TargetOf(repository, issue);
        if (chosen.Error is not null)
        {
            await TrackAsync(repository, issue, chosen, cancellationToken);
            if (await drafts.UntoldErrorAsync(repository, issue.Number, cancellationToken) is { } untold)
            {
                await onForge.Issues.CommentAsync(onForge.Project, issue.Number, $"AgentSwarm does not start this: {untold}", cancellationToken);
                await drafts.ErrorToldAsync(repository, issue.Number, untold, cancellationToken);
            }

            return;
        }

        if (await drafts.FindForIssueAsync(repository, issue.Number, cancellationToken) is { } draft)
        {
            await TrackAsync(repository, issue, chosen, cancellationToken);
            var result = await drafts.QueueAsync(draft, null, cancellationToken);
            if (result.Outcome == ControlOutcome.Refused)
            {
                logger.LogWarning("The draft of issue {Url} is not queued: {Errors}", issue.Url, string.Join(" ", result.Errors.SelectMany(e => e.Value)));
            }

            return;
        }

        var now = Now();
        await using var connection = await database.OpenAsync(cancellationToken);
        var (target, errors) = TaskTargets.Resolve(catalog.Current, chosen.Workspace is null ? chosen.Repository : null, chosen.Workspace);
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
                INSERT INTO tasks (id, repository, workspace, title, description, status, model, requires, issue_repository, issue_number, issue_url, created_at, updated_at)
                VALUES (@id, @Top, @Workspace, @Title, @description, @queued, @model, @requires, @repository, @Number, @Url, @now, @now)
                ON CONFLICT (issue_repository, issue_number) WHERE issue_number IS NOT NULL DO NOTHING
                """,
                new
                {
                    id,
                    repository,
                    target.Top,
                    target.Workspace,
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
                var (named, _) = await TaskStore.NameBranchesAsync(connection, transaction, id, target, new BranchTemplates(catalog.Current, options.Value.BranchTemplate), issue.Title, issue.Number);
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
    /// What an issue's labels put its task on: the repository or the workspace they name, else the issue's own
    /// repository. Nothing is guessed: with a label that names what is not there the task would do its work in the wrong place.
    /// </summary>
    private IssueTarget TargetOf(string repository, SourceIssue issue)
    {
        var repositories = Named(options.Value.RepositoryLabelPrefix);
        var workspaces = Named(options.Value.WorkspaceLabelPrefix);
        switch (repositories.Count + workspaces.Count)
        {
            case 0:
                return new IssueTarget(repository);
            case > 1:
                var labels = repositories.Select(r => options.Value.RepositoryLabelPrefix + r).Concat(workspaces.Select(w => options.Value.WorkspaceLabelPrefix + w));
                return new IssueTarget(repository, Error: $"Its labels name more than one repository or workspace, of which a task has one: {string.Join(", ", labels)}.");
        }

        var (target, errors) = TaskTargets.Resolve(catalog.Current, repositories.FirstOrDefault(), workspaces.FirstOrDefault());
        var error = target is null
            ? string.Join(' ', errors)
            : target.Workspace is null ? null : TaskTargets.IssueError(catalog.Current, target.Workspace, repository);
        return error is null ? new IssueTarget(target!.Top, target.Workspace) : new IssueTarget(repository, Error: error);

        List<string> Named(string prefix) =>
            [.. (issue.Labels ?? [])
                .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal))
                .Select(l => l[prefix.Length..].Trim())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)];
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

    private async Task SendBackAsync(string taskId, IReadOnlyList<RepositoryReview> requests, bool namesRepositories, CancellationToken cancellationToken)
    {
        var given = requests.Select(r => GivenReview.Of(r.Repository, r.Review)).ToList();
        if (await control.SendBackAsync(taskId, ReviewMessage(requests, namesRepositories), given, cancellationToken) == ControlOutcome.Done)
        {
            logger.LogInformation("Task {TaskId} goes back to work on a review.", taskId);
        }
    }

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    private sealed class PullRequestRow
    {
        public string Repository { get; init; } = "";
        public long? Number { get; init; }
    }
}

/// <summary>A review asking for changes, with the repository of its pull request, and whether the session was given it before it was edited.</summary>
public sealed record RepositoryReview(string Repository, ChangesRequested Review, bool Edited = false);
