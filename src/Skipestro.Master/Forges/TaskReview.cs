using System.Text;
using Dapper;
using Skipestro.Forges;
using Skipestro.Master.Tasks;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Forges;

/// <summary>What became of a decision on a task in review; <paramref name="Error"/> says why it was refused.</summary>
public sealed record ReviewDecision(ControlOutcome Outcome, string? Error = null)
{
    public static readonly ReviewDecision Done = new(ControlOutcome.Done);
}

/// <summary>
/// Decides on a task in review from the master rather than on its forge: accepted (its pull requests are merged),
/// sent back to its session with remarks, or declined (its pull requests are closed). A repository on no forge has
/// no pull request, and its pushed branch is left to a person; a task that changed nothing has only its report to judge.
/// </summary>
/// <remarks>
/// The forge comes first and the task's state after it, so a decision that failed halfway is made by asking again:
/// what is already merged or closed is passed over.
/// </remarks>
public sealed class TaskReview(SqliteDatabase database, IForgeRegistry forges, TaskControl control, ILogger<TaskReview> logger)
{
    /// <summary>Heads the remarks a session is sent back with.</summary>
    public const string Remarks =
        "Your work on this task was reviewed and is sent back. Work these remarks in, commit what you changed, if anything, and stop. "
        + "If the result is a report rather than changes, end with the whole report again, not only with what is new in it.\n\n";

    // Heads what is left on the pull requests of a task sent back.
    private const string SentBack = "Sent back to the agent:\n\n";

    /// <summary>
    /// Whether a comment is one Skipestro left itself. Its author does not tell, as the master may act as a person who comments too.
    /// What a declined task ended with begins with the comment left then.
    /// </summary>
    internal static bool IsOwnComment(string body, string? end) =>
        body.StartsWith(SentBack.TrimEnd(), StringComparison.Ordinal)
        || (body.StartsWith("Declined", StringComparison.Ordinal) && end?.StartsWith(body.Trim(), StringComparison.Ordinal) == true);

    /// <summary>
    /// Merges the task's pull requests, one after another, and ends the task as done. Only the commits its worker
    /// reported are merged. A pull request that cannot be merged leaves the task in review; those merged before it
    /// stay merged, and the error names them.
    /// </summary>
    public Task<ReviewDecision> AcceptAsync(string id, CancellationToken cancellationToken) =>
        DecideAsync(
            id,
            async changes =>
            {
                if (changes.FirstOrDefault(c => c.OnForge is not null && c.PullNumber is null) is { } waiting)
                {
                    return Refused($"The pull request in {waiting.Repository} is not opened yet; try again in a moment.");
                }

                var merged = new List<string>();
                foreach (var change in changes)
                {
                    if (change.OnForge is not { } repository)
                    {
                        continue;
                    }

                    if (await MergeAsync(repository, change, cancellationToken) is { } error)
                    {
                        var before = merged.Count > 0 ? $" Already merged: {string.Join(", ", merged)}." : "";
                        return Refused($"The pull request in {change.Repository} was not merged: {error}{before}");
                    }

                    merged.Add(change.Repository);
                }

                var reason = new StringBuilder("Accepted.");
                if (merged.Count > 0)
                {
                    reason.Append(" Merged: ").AppendJoin(", ", merged).Append('.');
                }

                if (changes.Where(c => c.OnForge is null).Select(c => $"{c.Repository} ({c.Branch})").ToList() is { Count: > 0 } left)
                {
                    reason.Append(" Pushed, but on no forge to merge it: ").AppendJoin(", ", left).Append('.');
                }

                await control.EndFromForgeAsync(id, SwarmTaskStatus.Done, reason.ToString(), cancellationToken);
                return ReviewDecision.Done;
            },
            cancellationToken);

    /// <summary>
    /// Sends the task back to its session with remarks, or to the queue if its worker is gone. The remarks are also
    /// left as a comment on its pull requests, for whoever reads them later.
    /// </summary>
    public Task<ReviewDecision> SendBackAsync(string id, string? remarks, CancellationToken cancellationToken) =>
        SendBackAsync(id, PersonMessage.New(remarks?.Trim() ?? ""), cancellationToken);

    /// <inheritdoc cref="SendBackAsync(string, string?, CancellationToken)"/>
    /// <remarks>The comments that go with the message are on the pull requests already, so only what the person wrote is left there.</remarks>
    internal Task<ReviewDecision> SendBackAsync(string id, PersonMessage said, CancellationToken cancellationToken) =>
        DecideAsync(
            id,
            async changes =>
            {
                if (said.Text.Length == 0)
                {
                    return Refused("Say what is to be changed.");
                }

                var outcome = await control.SendBackAsync(id, Remarks + said.Text, null, cancellationToken, said);
                if (outcome != ControlOutcome.Done)
                {
                    return new ReviewDecision(outcome);
                }

                var remarks = said.Parts?.Text ?? said.Text;
                if (remarks.Length == 0)
                {
                    return ReviewDecision.Done;
                }

                // The agent is at work already; a comment that cannot be left must not make the caller send it back twice.
                try
                {
                    await CommentAsync(changes, SentBack + remarks, cancellationToken);
                }
                catch (ForgeException ex)
                {
                    logger.LogWarning(ex, "Task {TaskId}: the remarks could not be left on its pull requests.", id);
                }

                return ReviewDecision.Done;
            },
            cancellationToken);

    /// <summary>Closes the task's pull requests without merging and cancels the task. What is merged already stays merged.</summary>
    public Task<ReviewDecision> DeclineAsync(string id, string? reason, CancellationToken cancellationToken) =>
        DecideAsync(
            id,
            async changes =>
            {
                var text = string.IsNullOrWhiteSpace(reason) ? "Declined." : $"Declined: {reason.Trim()}";
                var merged = new List<string>();
                foreach (var change in changes.Where(c => c.PullNumber is not null))
                {
                    if (change.OnForge is not { } repository)
                    {
                        continue;
                    }

                    var number = change.PullNumber!.Value;
                    var state = (await repository.Forge.GetPullRequestAsync(repository.Project, number, cancellationToken)).State;
                    if (state == PullRequestState.Merged)
                    {
                        merged.Add(change.Repository);
                    }
                    else if (state == PullRequestState.Open)
                    {
                        await repository.Forge.CommentPullRequestAsync(repository.Project, number, text, cancellationToken);
                        await repository.Forge.ClosePullRequestAsync(repository.Project, number, cancellationToken);
                    }
                }

                var error = merged.Count > 0 ? $"{text} Already merged: {string.Join(", ", merged)}." : text;
                await control.EndFromForgeAsync(id, SwarmTaskStatus.Cancelled, error, cancellationToken);
                return ReviewDecision.Done;
            },
            cancellationToken);

    /// <summary>Merges a pull request unless it is merged; the reason if it could not be.</summary>
    private static async Task<string?> MergeAsync(ForgeRepository repository, ReviewedChange change, CancellationToken cancellationToken)
    {
        var number = change.PullNumber!.Value;
        switch ((await repository.Forge.GetPullRequestAsync(repository.Project, number, cancellationToken)).State)
        {
            case PullRequestState.Merged:
                return null;
            case PullRequestState.ClosedWithoutMerge:
                return "it was closed.";
        }

        return await repository.Forge.MergePullRequestAsync(repository.Project, number, change.CommitSha, cancellationToken);
    }

    private static async Task CommentAsync(IEnumerable<ReviewedChange> changes, string text, CancellationToken cancellationToken)
    {
        foreach (var change in changes)
        {
            if (change is { OnForge: { } repository, PullNumber: { } number })
            {
                await repository.Forge.CommentPullRequestAsync(repository.Project, number, text, cancellationToken);
            }
        }
    }

    private async Task<ReviewDecision> DecideAsync(
        string id,
        Func<IReadOnlyList<ReviewedChange>, Task<ReviewDecision>> decide,
        CancellationToken cancellationToken)
    {
        string? status;
        List<ReviewedChange> changes;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            status = await connection.QuerySingleOrDefaultAsync<string>("SELECT status FROM tasks WHERE id = @id", new { id });
            changes = (await connection.QueryAsync<ReviewedChange>(
                """
                SELECT repository AS Repository, branch AS Branch, commit_sha AS CommitSha, pr_number AS PullNumber
                FROM task_changes WHERE task_id = @id ORDER BY repository
                """,
                new { id })).ToList();
        }

        if (status != SwarmTaskStatus.InReview)
        {
            return new ReviewDecision(status is null ? ControlOutcome.NotFound : ControlOutcome.WrongState);
        }

        foreach (var change in changes)
        {
            change.OnForge = forges.Find(change.Repository);
        }

        try
        {
            return await decide(changes);
        }
        catch (ForgeException ex)
        {
            logger.LogWarning(ex, "Task {TaskId}: the forge failed while it was being reviewed.", id);
            return Refused($"The forge failed; the task is still in review. {ex.Message}");
        }
    }

    private static ReviewDecision Refused(string error) => new(ControlOutcome.Refused, error);

    private sealed class ReviewedChange
    {
        public string Repository { get; init; } = "";
        public string Branch { get; init; } = "";
        public string CommitSha { get; init; } = "";
        public long? PullNumber { get; init; }

        /// <summary>The repository on its forge, or null if it is on none.</summary>
        public ForgeRepository? OnForge { get; set; }
    }
}
