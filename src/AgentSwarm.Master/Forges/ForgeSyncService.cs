using AgentSwarm.Forges;
using AgentSwarm.Master.Catalog;
using AgentSwarm.Messaging.Sqlite;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Keeps tasks and forges in step. Each forge is followed and written to on its own, so that one that is slow or down
/// holds up no other, and followed anew when the catalog changes about it.
/// </summary>
public sealed class ForgeSyncService(
    SqliteDatabase database,
    IForgeRegistry forges,
    ICatalog catalog,
    ForgeObserver observer,
    ForgePublisher publisher,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<ForgeSyncService> logger) : BackgroundService
{
    /// <summary>How long a watcher that broke off is left alone.</summary>
    internal static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Checked here, since a loop that failed at its start would go unnoticed among the others, which never end.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Value.ForgeSyncInterval, TimeSpan.Zero);
        var runs = new Dictionary<string, Run>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                var seen = catalog.Current;
                Apply(runs, forges.Forges, stoppingToken);
                await catalog.ChangedAsync(seen, stoppingToken);
            }
        }
        finally
        {
            foreach (var run in runs.Values)
            {
                await run.Stop.CancelAsync();
            }

            await Task.WhenAll(runs.Values.Select(r => r.Task));
            foreach (var run in runs.Values)
            {
                run.Stop.Dispose();
            }
        }
    }

    private void Apply(Dictionary<string, Run> runs, IReadOnlyList<ConnectedForge> wanted, CancellationToken stoppingToken)
    {
        foreach (var run in runs.Values.Where(r => !wanted.Any(f => ReferenceEquals(f, r.Forge))))
        {
            run.Stop.Cancel();
        }

        // Nobody waits here for a run to end, which may take as long as its forge lets it; the next one of the forge does.
        foreach (var forge in wanted)
        {
            var before = runs.GetValueOrDefault(forge.Name);
            if (!ReferenceEquals(before?.Forge, forge) || before!.Stop.IsCancellationRequested)
            {
                var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                runs[forge.Name] = new Run(forge, stop, FollowAsync(forge, before, stop.Token, stoppingToken));
            }
        }
    }

    /// <summary>
    /// Follows the forge until <paramref name="stop"/>, which leaves what is being done to be finished: a comment that was
    /// written but not noted would be written again. Only <paramref name="stoppingToken"/> cuts that short.
    /// </summary>
    private async Task FollowAsync(ConnectedForge forge, Run? before, CancellationToken stop, CancellationToken stoppingToken)
    {
        if (before is not null)
        {
            await before.Task;
            before.Stop.Dispose();
        }

        try
        {
            await Task.WhenAll(ObserveAsync(forge, stop, stoppingToken), PublishAsync(forge, stop, stoppingToken));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task ObserveAsync(ConnectedForge forge, CancellationToken stop, CancellationToken stoppingToken)
    {
        var watched = new ForgeWatchList(database, forge, options.Value.ImportLabel);
        while (true)
        {
            // A watcher deals with its forge's failures itself, so whatever ends the stream is a fault in it or in the master.
            await StepAsync(
                forge,
                "Watching",
                async () =>
                {
                    await foreach (var observation in forge.Watcher.WatchAsync(watched, stop))
                    {
                        await StepAsync(forge, "Following", () => observer.HandleAsync(forge, observation, stoppingToken), stoppingToken);
                        stop.ThrowIfCancellationRequested();
                    }
                },
                stop);
            await Task.Delay(RestartDelay, timeProvider, stop);
        }
    }

    private async Task PublishAsync(ConnectedForge forge, CancellationToken stop, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.ForgeSyncInterval, timeProvider);
        do
        {
            await StepAsync(forge, "Opening pull requests", () => publisher.OpenPullRequestsAsync(forge, stoppingToken), stoppingToken);
            await StepAsync(forge, "Updating issues", () => publisher.UpdateIssuesAsync(forge, stoppingToken), stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    private async Task StepAsync(ConnectedForge forge, string name, Func<Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "{Step} failed for forge {Forge}; it is tried again.", name, forge.Name);
        }
    }

    private sealed record Run(ConnectedForge Forge, CancellationTokenSource Stop, Task Task);
}
