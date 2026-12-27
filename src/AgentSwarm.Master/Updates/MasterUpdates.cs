using AgentSwarm.HerdrMods;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Updates;

/// <summary>
/// Looks for releases newer than this master, to tell of them. Installing one is for <c>agentswarm upgrade</c>: whoever got hold
/// of the master must not be able to replace programs of the machine.
/// </summary>
public sealed class MasterUpdates(
    IOptions<MasterOptions> options,
    ReleaseTrust trust,
    HttpClient http,
    TimeProvider timeProvider,
    ILogger<MasterUpdates> logger) : BackgroundService
{
    private volatile Found _found = new(null, null);

    internal string Current { get; init; } = NodeVersion.Current;

    /// <summary>What <c>GET /update</c> tells.</summary>
    public MasterUpdateView View()
    {
        var found = _found;
        return new MasterUpdateView(Current, found.Version, found.Problem, HerdrMod.Revision);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Releases.Source))
        {
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(options.Value.Releases.CheckInterval, timeProvider);
            do
            {
                await LookAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The master stops.
        }
    }

    internal async Task LookAsync(CancellationToken cancellationToken)
    {
        if (options.Value.Releases.Source is not { Length: > 0 } source)
        {
            _found = new Found(null, "The master's settings name no source of releases (Master:Releases:Source).");
            return;
        }

        string? problem = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var manifest = await new ReleaseFeed(source, http).ReadAsync(trust, limit.Token);
            _found = new Found(SemVersion.IsOlder(Current, manifest.Version) ? manifest.Version.Split('+')[0] : null, null);
            return;
        }
        catch (ReleaseException ex)
        {
            problem = ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            problem = $"{source} did not answer.";
        }

        if (_found.Problem != problem)
        {
            logger.LogWarning("Could not look for a newer release: {Problem}", problem);
        }

        _found = new Found(null, problem);
    }

    private sealed record Found(string? Version, string? Problem);
}

/// <summary>The master's version and the newer one there is.</summary>
/// <param name="Problem">What is wrong with looking for a newer version.</param>
/// <param name="ModRevision">What the mod in Herdr is to be at.</param>
public sealed record MasterUpdateView(string Current, string? Available, string? Problem, string ModRevision);
