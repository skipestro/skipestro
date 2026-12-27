using System.ComponentModel;
using System.Runtime.Versioning;
using System.ServiceProcess;
using AgentSwarm.HerdrMods;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Updates;

/// <summary>
/// Looks for releases newer than this master and has the updater install them: a service of its own, as the master must not be
/// able to change its own program, let alone be off while it is replaced.
/// </summary>
public sealed class MasterUpdates(
    IOptions<MasterOptions> options,
    ReleaseTrust trust,
    IUpdaterService updater,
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
        var updating = updater.IsRunning;
        var status = string.IsNullOrWhiteSpace(options.Value.Releases.StatusPath) ? null : UpdaterStatus.Read(options.Value.Releases.StatusPath);
        var failure = updating || status is null or { Step: "Done" } ? null : status.Error ?? $"It was cut short: {status.Step}.";

        // Without a version it failed before it had read the release.
        var error = found.Version is not null && (status?.Version.Length == 0 || SemVersion.AreSame(status?.Version, found.Version)) ? failure : null;
        var unfinished = SemVersion.AreSame(status?.Version, Current) && failure is not null ? $"The last update did not go through to its end: {failure}" : null;
        return new MasterUpdateView(
            Current,
            found.Version,
            updating,
            updating && status?.Step is not ("Failed" or "Done") ? status?.Step : null,
            error,
            found.Problem ?? unfinished,
            HerdrMod.Revision);
    }

    /// <summary>Has the release there now installed; null once that has begun, or why it cannot.</summary>
    public async Task<string?> StartAsync(string? expected, CancellationToken cancellationToken)
    {
        await LookAsync(cancellationToken);
        if (_found.Version is not { } version)
        {
            return _found.Problem ?? "There is no newer release.";
        }

        if (expected is not null && !SemVersion.AreSame(expected, version))
        {
            return $"The release is {version} by now, not {expected}.";
        }

        if (updater.IsRunning)
        {
            return null;
        }

        logger.LogInformation("The updater is told to install {Version}.", version);
        return updater.Start();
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

/// <summary>
/// The master's version, the newer one there is, whether it is being installed and at which step.
/// </summary>
/// <param name="Error">Why the available version could not be installed.</param>
/// <param name="Problem">What else is wrong: with looking for a newer version, or with what the last update left.</param>
/// <param name="ModRevision">What the mod in Herdr is to be at.</param>
public sealed record MasterUpdateView(
    string Current, string? Available, bool Updating, string? Step, string? Error, string? Problem, string ModRevision);

/// <summary>The updater's service.</summary>
public interface IUpdaterService
{
    bool IsRunning { get; }

    /// <summary>Starts it; returns why it could not be.</summary>
    string? Start();
}

/// <summary>The updater as install-master.ps1 registers it, letting the master's account start it and see whether it runs.</summary>
internal sealed class WindowsUpdaterService : IUpdaterService
{
    public bool IsRunning => OperatingSystem.IsWindows() && Runs();

    public string? Start() => OperatingSystem.IsWindows() ? StartService() : "The master is updated on Windows only.";

    [SupportedOSPlatform("windows")]
    private static bool Runs()
    {
        try
        {
            using var service = new ServiceController(UpdaterStatus.ServiceName);
            return service.Status != ServiceControllerStatus.Stopped;
        }
        catch (InvalidOperationException)
        {
            // Not installed, as in a development run.
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? StartService()
    {
        try
        {
            using var service = new ServiceController(UpdaterStatus.ServiceName);
            service.Start();
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return $"The updater could not be started: {(ex.InnerException as Win32Exception ?? (Exception)ex).Message} Install the master again with deploy/install-master.ps1.";
        }
    }
}
