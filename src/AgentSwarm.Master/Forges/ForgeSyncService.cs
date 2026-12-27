using AgentSwarm.Forges;
using AgentSwarm.Messaging.Sqlite;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Keeps tasks and forges in step. Each forge is followed and written to on its own, so that one that is slow or down
/// holds up no other.
/// </summary>
public sealed class ForgeSyncService(
    SqliteDatabase database,
    IForgeRegistry forges,
    ForgeObserver observer,
    ForgePublisher publisher,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<ForgeSyncService> logger) : BackgroundService
{
    /// <summary>How long a watcher that broke off is left alone.</summary>
    internal static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Checked here, since a loop that failed at its start would go unnoticed among the others, which never end.
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Value.ForgeSyncInterval, TimeSpan.Zero);
        return Task.WhenAll(forges.Forges.SelectMany(f => new[] { ObserveAsync(f, stoppingToken), PublishAsync(f, stoppingToken) }));
    }

    private async Task ObserveAsync(ConnectedForge forge, CancellationToken stoppingToken)
    {
        var watched = new ForgeWatchList(database, forge);
        while (true)
        {
            // A watcher deals with its forge's failures itself, so whatever ends the stream is a fault in it or in the master.
            await StepAsync(
                forge,
                "Watching",
                async () =>
                {
                    await foreach (var observation in forge.Watcher.WatchAsync(watched, stoppingToken))
                    {
                        await StepAsync(forge, "Following", () => observer.HandleAsync(forge, observation, stoppingToken), stoppingToken);
                    }
                },
                stoppingToken);
            await Task.Delay(RestartDelay, timeProvider, stoppingToken);
        }
    }

    private async Task PublishAsync(ConnectedForge forge, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.ForgeSyncInterval, timeProvider);
        do
        {
            await StepAsync(forge, "Opening pull requests", () => publisher.OpenPullRequestsAsync(forge, stoppingToken), stoppingToken);
            await StepAsync(forge, "Updating issues", () => publisher.UpdateIssuesAsync(forge, stoppingToken), stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task StepAsync(ConnectedForge forge, string name, Func<Task> step, CancellationToken stoppingToken)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "{Step} failed for forge {Forge}; it is tried again.", name, forge.Name);
        }
    }
}
