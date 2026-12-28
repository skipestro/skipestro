namespace AgentSwarm.Forges;

/// <summary>Whom an issue is assigned to; the master's user counts also among others.</summary>
public enum IssueAssignee
{
    Nobody,

    /// <summary>The forge user the master acts as.</summary>
    Master,
    SomeoneElse,
}

/// <summary>An open issue, with the names of all its labels.</summary>
public sealed record SourceIssue(long Number, string Title, string Body, string Url, IssueAssignee Assignee, IReadOnlyList<string>? Labels = null);

/// <summary>Whether an issue is open, and whom it is assigned to.</summary>
public sealed record IssueStatus(bool Open, IssueAssignee Assignee);

/// <summary>
/// A user of the forge: <paramref name="Name"/> is the full name, else the login, and <paramref name="Email"/> the address
/// by which the forge links commits to the account, or null if it tells none.
/// </summary>
public sealed record ForgeUser(string Name, string? Email);

/// <summary>A pull request as the forge numbers and shows it.</summary>
public sealed record PullRequest(long Number, string Url);

/// <summary>
/// A repository on the forge: its path there, the address to clone it from over SSH and its default branch.
/// </summary>
public sealed record ForgeProject(string Project, string Url, string DefaultBranch);

/// <summary>Where a pull request stands.</summary>
public enum PullRequestState
{
    Open,
    Merged,
    ClosedWithoutMerge,
}

/// <summary>A comment of a review on one place in the code. Its id never changes; its line may, once the code moves.</summary>
public sealed record ReviewComment(long Id, string Path, long? Line, string Body);

/// <summary>
/// A review that asked for changes. Its id never changes and is no other review's on the pull request; ids need not grow in the
/// order the reviews were submitted.
/// </summary>
public sealed record ChangesRequested(long ReviewId, string Body, IReadOnlyList<ReviewComment> Comments);

/// <summary>
/// A pull request's state and the reviews on it that ask for changes, oldest first. They are told to an agent as what to do, so
/// only those of people who may write to the repository are among them, and none whose reviewer has approved since or that was dismissed.
/// </summary>
public sealed record PullRequestStatus(PullRequestState State, IReadOnlyList<ChangesRequested> ChangeRequests);

/// <summary>
/// Where tasks come from: open issues, ready for an agent once assigned to the forge user the master acts as and
/// drafts while nobody has them, kept informed through comments. A project is the repository's path on the forge, e.g. <c>team/app</c>.
/// </summary>
/// <remarks>Every call fails with a <see cref="ForgeException"/> and nothing else, unless it was cancelled.</remarks>
public interface IIssueTracker
{
    /// <summary>Every open issue.</summary>
    Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken);

    /// <summary>Where the issue stands, or null if the forge has it no more.</summary>
    Task<IssueStatus?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken);

    /// <summary>Assigns the issue to the user the master acts as.</summary>
    Task AssignAsync(string project, long issue, CancellationToken cancellationToken);

    Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken);

    /// <summary>Closes the issue; closing a closed issue does nothing.</summary>
    Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken);
}

/// <summary>The Git host's API: pull requests and their reviews. Git itself runs on the workers.</summary>
/// <remarks>Every call fails with a <see cref="ForgeException"/> and nothing else, unless it was cancelled.</remarks>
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

    /// <summary>
    /// Leaves a comment on the pull request. Not the same as commenting on an issue: only some forges number the two together.
    /// </summary>
    Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken);

    /// <summary>Replaces the pull request's description.</summary>
    Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken);

    /// <summary>The repositories the user the master acts as can push to, without archived ones.</summary>
    Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The user the master acts as, who is also the author of the agent's commits.
    /// </summary>
    Task<ForgeUser> GetUserAsync(CancellationToken cancellationToken);
}
