namespace Skipestro.Forges;

/// <summary>An issue as it reads now, with the names of all its labels.</summary>
public sealed record SourceIssue(long Number, string Title, string Body, string Url, IReadOnlyList<string> Labels, bool Open = true);

/// <summary>Where an issue is on its forge.</summary>
public sealed record IssueAddress(string Project, long Number);

/// <summary>A pull request as the forge numbers and shows it.</summary>
public sealed record PullRequest(long Number, string Url);

/// <summary>
/// A repository on the forge: its path there, the address workers are to clone it from and its default branch.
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
/// What somebody wrote on a pull request: a comment, one on a place in the code, or what a review says itself. Its id never changes and is no
/// other's on the pull request. <paramref name="MayWrite"/> says whether the author may write to the repository, null if the forge does not tell.
/// </summary>
/// <param name="Id">What it is called by.</param>
/// <param name="Author">Who wrote it; empty if the account is gone.</param>
/// <param name="At">When.</param>
/// <param name="Path">The file it is on, or null.</param>
/// <param name="Line">The line it is on, or null.</param>
/// <param name="Body">What it says.</param>
/// <param name="MayWrite">Whether the author may write to the repository.</param>
/// <param name="ReviewId">The review it belongs to, or null.</param>
/// <param name="Asked">Whether that review is among <see cref="PullRequestStatus.ChangeRequests"/>.</param>
public sealed record PullRequestComment(
    string Id,
    string Author,
    DateTimeOffset At,
    string? Path,
    long? Line,
    string Body,
    bool? MayWrite,
    long? ReviewId = null,
    bool Asked = false);

/// <summary>
/// Where tasks may come from: issues, closed once their tasks are done. A project is the repository's path on the forge, e.g. <c>team/app</c>.
/// </summary>
/// <remarks>Every call fails with a <see cref="ForgeException"/> and nothing else, unless it was cancelled.</remarks>
public interface IIssueTracker
{
    /// <summary>The issue a web address leads to, or null if it leads to none on this forge. Nothing is asked of the forge.</summary>
    IssueAddress? FindAddress(string url);

    /// <summary>Every open issue.</summary>
    Task<IReadOnlyList<SourceIssue>> FetchOpenAsync(string project, CancellationToken cancellationToken);

    /// <summary>The issue, open or closed, or null if the forge has none by that number, be it a pull request.</summary>
    Task<SourceIssue?> GetIssueAsync(string project, long issue, CancellationToken cancellationToken);

    /// <summary>Closes the issue; closing a closed issue does nothing.</summary>
    Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken);
}

/// <summary>The Git host's API: pull requests and their reviews. Git itself runs on the nodes.</summary>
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

    /// <summary>Everything written on the pull request that says something, oldest first, whoever wrote it.</summary>
    Task<IReadOnlyList<PullRequestComment>> GetCommentsAsync(string project, long number, CancellationToken cancellationToken);

    /// <summary>
    /// Merges the pull request the way its repository merges by default, if its head is still
    /// <paramref name="headCommit"/>.
    /// </summary>
    /// <returns>Null once it is merged, else why the forge would not merge it, as a sentence.</returns>
    Task<string?> MergePullRequestAsync(string project, long number, string headCommit, CancellationToken cancellationToken);

    /// <summary>Closes the pull request without merging it.</summary>
    Task ClosePullRequestAsync(string project, long number, CancellationToken cancellationToken);

    /// <summary>Leaves a comment on the pull request.</summary>
    Task CommentPullRequestAsync(string project, long number, string body, CancellationToken cancellationToken);

    /// <summary>Replaces the pull request's description.</summary>
    Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken);

    /// <summary>The repositories the user the master acts as can push to, without archived ones.</summary>
    Task<IReadOnlyList<ForgeProject>> GetProjectsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What git can sign in with to read and push this one project over HTTPS, for a short time, or null if the forge makes nothing
    /// that may leave the master: the token the master itself signs in with never does.
    /// </summary>
    Task<GitSignIn?> SignInToGitAsync(string project, CancellationToken cancellationToken) => Task.FromResult<GitSignIn?>(null);

    /// <summary>Where the master itself reads the project with git. What it signs in with may be its own token, so it never leaves the master.</summary>
    Task<GitRemote> GetGitRemoteAsync(string project, CancellationToken cancellationToken);
}

/// <summary>An address git fetches from, and what to sign in with there; null for a remote that asks for nothing.</summary>
public sealed record GitRemote(string Url, GitSignIn? SignIn);

/// <summary>A user name and a password for git, good at the addresses under <paramref name="Site"/> only.</summary>
public sealed record GitSignIn(string Site, string UserName, string Password)
{
    /// <summary>Without the password, so that it gets into no log.</summary>
    public override string ToString() => $"{UserName} at {Site}";
}
