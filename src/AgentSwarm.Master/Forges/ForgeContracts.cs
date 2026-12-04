namespace AgentSwarm.Master.Forges;

/// <summary>An issue that is ready for an agent, with the names of all its labels.</summary>
public sealed record SourceIssue(long Number, string Title, string Body, string Url, IReadOnlyList<string>? Labels = null);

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
/// Where tasks come from: issues marked ready, claimed and kept up to date through labels and comments.
/// A project is the repository's path on the forge, e.g. <c>team/app</c>.
/// </summary>
public interface ITaskSource
{
    /// <summary>Creates the labels the project lacks.</summary>
    Task EnsureLabelsAsync(string project, IReadOnlyList<string> labels, CancellationToken cancellationToken);

    /// <summary>Open issues that carry the ready label.</summary>
    Task<IReadOnlyList<SourceIssue>> FetchReadyAsync(string project, string readyLabel, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the issue's agent labels (those in <paramref name="agentLabels"/>) with
    /// <paramref name="label"/>, or removes them all when it is null; other labels stay.
    /// </summary>
    Task SetAgentLabelAsync(string project, long issue, string? label, IReadOnlyList<string> agentLabels, CancellationToken cancellationToken);

    Task CommentAsync(string project, long issue, string body, CancellationToken cancellationToken);

    /// <summary>Closes the issue; closing a closed issue does nothing.</summary>
    Task CloseIssueAsync(string project, long issue, CancellationToken cancellationToken);
}

/// <summary>The Git host's API: pull requests and their reviews. Git itself runs on the workers.</summary>
public interface IForge
{
    /// <summary>The open or past pull request from <paramref name="head"/>, created if there is none.</summary>
    Task<PullRequest> FindOrCreatePullRequestAsync(
        string project,
        string head,
        string baseBranch,
        string title,
        string body,
        CancellationToken cancellationToken);

    Task<PullRequestStatus> GetPullRequestAsync(string project, long number, CancellationToken cancellationToken);

    /// <summary>Replaces the pull request's description.</summary>
    Task UpdatePullRequestBodyAsync(string project, long number, string body, CancellationToken cancellationToken);
}
