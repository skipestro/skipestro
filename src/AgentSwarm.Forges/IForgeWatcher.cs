namespace AgentSwarm.Forges;

/// <summary>
/// What a forge looks like now, in one respect. Never what has changed: an observation may be lost, since the next one
/// says the same again.
/// </summary>
public abstract record ForgeObservation(string Project);

/// <summary>Every open issue of a project.</summary>
public sealed record OpenIssues(string Project, IReadOnlyList<SourceIssue> Issues) : ForgeObservation(Project);

/// <summary>Where a watched pull request stands.</summary>
public sealed record ObservedPullRequest(string Project, long Number, PullRequestStatus Status) : ForgeObservation(Project);

/// <summary>A pull request by its project and number.</summary>
public sealed record WatchedPullRequest(string Project, long Number);

/// <summary>What the master wants to know of one forge. It changes as tasks come and go, so it is asked for anew each time.</summary>
public interface IForgeWatchList
{
    /// <summary>The projects whose open issues are wanted.</summary>
    Task<IReadOnlyList<string>> GetIssueProjectsAsync(CancellationToken cancellationToken);

    /// <summary>The pull requests of tasks that have not ended.</summary>
    Task<IReadOnlyList<WatchedPullRequest>> GetPullRequestsAsync(CancellationToken cancellationToken);
}

/// <summary>Keeps looking at one forge, in the way and at the pace that suit it.</summary>
public interface IForgeWatcher
{
    /// <summary>
    /// Observes the forge until cancelled, everything on the list first. A forge that fails is the watcher's own
    /// business: it logs that and tries again, and the stream goes on. Only a failure of <paramref name="watched"/> passes through.
    /// </summary>
    IAsyncEnumerable<ForgeObservation> WatchAsync(IForgeWatchList watched, CancellationToken cancellationToken);
}
