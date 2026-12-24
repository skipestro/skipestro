using AgentSwarm.Contracts;

namespace AgentSwarm.Master.Forges;

/// <summary>An issue assigned to the agent, with the names of all its labels.</summary>
public sealed record SourceIssue(long Number, string Title, string Body, string Url, IReadOnlyList<string>? Labels = null);

/// <summary>Whether an issue is open, and whether it is assigned to the forge user the master acts as.</summary>
public sealed record IssueStatus(bool Open, bool Assigned);

/// <summary>A pull request as the forge numbers and shows it.</summary>
public sealed record PullRequest(long Number, string Url);

/// <summary>Where a pull request stands.</summary>
public enum PullRequestState
{
    Open,
    Merged,
    ClosedWithoutMerge,
}

/// <summary>A comment of a review on one place in the code.</summary>
public sealed record ReviewComment(string Path, long? Line, string Body);

/// <summary>A review that asked for changes.</summary>
public sealed record ChangesRequested(long ReviewId, string Body, IReadOnlyList<ReviewComment> Comments);

/// <summary>A pull request's state and the reviews on it that asked for changes, oldest first.</summary>
public sealed record PullRequestStatus(PullRequestState State, IReadOnlyList<ChangesRequested> ChangeRequests);

/// <summary>
/// Where tasks come from: open issues assigned to the forge user the master acts as, kept informed
/// through comments. A project is the repository's path on the forge, e.g. <c>team/app</c>.
/// </summary>
public interface ITaskSource
{
    /// <summary>Open issues assigned to the user the master acts as.</summary>
    Task<IReadOnlyList<SourceIssue>> FetchAssignedAsync(string project, CancellationToken cancellationToken);

    /// <summary>Where the issue stands, or null if the forge has it no more.</summary>
    Task<IssueStatus?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken);

    Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken);

    /// <summary>Closes the issue; closing a closed issue does nothing.</summary>
    Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken);
}

/// <summary>The Git host's API: pull requests and their reviews. Git itself runs on the workers.</summary>
public interface IForge
{
    /// <summary>
    /// The open pull request from <paramref name="head"/>, created if there is none. A closed one is never
    /// reused: a task started again after its pull request was closed gets a new one.
    /// </summary>
    Task<PullRequest> FindOrCreatePullRequestAsync(
        string project,
        string head,
        string baseBranch,
        string title,
        string body,
        CancellationToken cancellationToken);

    Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken);

    /// <summary>
    /// Merges the pull request the way its repository merges by default, if its head is still
    /// <paramref name="headCommit"/>.
    /// </summary>
    /// <returns>Null once it is merged, else why the forge would not merge it, as a sentence.</returns>
    Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken);

    /// <summary>Closes the pull request without merging it.</summary>
    Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken);

    /// <summary>Replaces the pull request's description.</summary>
    Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken);

    /// <summary>
    /// The user the master acts as, as the author of the agent's commits: its full name, else its login,
    /// and its email, so that the forge links the commits to that account.
    /// </summary>
    Task<CommitAuthor> GetCommitAuthorAsync(CancellationToken cancellationToken);
}
