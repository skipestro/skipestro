using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace AgentSwarm.Forges;

/// <summary>
/// Watches a forge by asking it at intervals, for adapters with no better way. What cannot be read is left out until
/// the next round; a forge that asks to be left alone for a while is.
/// </summary>
public sealed class PollingForgeWatcher(
    IIssueTracker issues,
    IForge forge,
    ForgeSettings settings,
    TimeProvider timeProvider,
    ILogger<PollingForgeWatcher> logger) : IForgeWatcher
{
    // Keeps an interval of zero from asking without a pause.
    private static readonly TimeSpan ShortestWait = TimeSpan.FromMilliseconds(100);

    public async IAsyncEnumerable<ForgeObservation> WatchAsync(IForgeWatchList watched, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(watched);
        var pause = new Pause();
        var nextIssues = DateTimeOffset.MinValue;
        var nextPulls = DateTimeOffset.MinValue;
        while (true)
        {
            var now = timeProvider.GetUtcNow();
            if (now >= nextIssues)
            {
                nextIssues = now + settings.IssuePollInterval;
                foreach (var project in await watched.GetIssueProjectsAsync(cancellationToken))
                {
                    if (await ReadAsync(project, "the open issues", () => issues.FetchOpenAsync(project, cancellationToken), pause) is { } open)
                    {
                        yield return new OpenIssues(project, open);
                    }
                }
            }

            if (now >= nextPulls)
            {
                nextPulls = now + settings.PullRequestPollInterval;
                foreach (var (project, number) in await watched.GetPullRequestsAsync(cancellationToken))
                {
                    if (await ReadAsync(project, $"pull request {number}", () => forge.GetPullRequestAsync(project, number, cancellationToken), pause) is { } status)
                    {
                        yield return new ObservedPullRequest(project, number, status);
                    }
                }
            }

            var next = nextIssues < nextPulls ? nextIssues : nextPulls;
            var wait = (pause.Until > next ? pause.Until : next) - timeProvider.GetUtcNow();
            await Task.Delay(wait > ShortestWait ? wait : ShortestWait, timeProvider, cancellationToken);
        }
    }

    /// <summary>What the forge answers, or null if it failed or wants to be left alone.</summary>
    private async Task<T?> ReadAsync<T>(string project, string what, Func<Task<T>> read, Pause pause)
        where T : class
    {
        if (pause.Until > timeProvider.GetUtcNow())
        {
            return null;
        }

        try
        {
            return await read();
        }
        catch (ForgeException ex)
        {
            if (ex.RetryAfter is { } delay)
            {
                pause.Until = timeProvider.GetUtcNow() + delay;
            }

            logger.LogWarning(ex, "Could not read {What} of {Project}; tried again on the next round.", what, project);
            return null;
        }
    }

    /// <summary>Until when the forge wants to be left alone.</summary>
    private sealed class Pause
    {
        public DateTimeOffset Until { get; set; } = DateTimeOffset.MinValue;
    }
}
