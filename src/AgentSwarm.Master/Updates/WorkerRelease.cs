using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Master.Updates;

/// <summary>
/// The build of the worker that came with this master, in <c>release</c> in its program folder. Workers follow the
/// master's version, so this is the one they are to run.
/// </summary>
public sealed class WorkerRelease(ReleaseTrust trust, ILogger<WorkerRelease> logger)
{
    private volatile string? _version;

    /// <summary>The version workers can change to; null while there is none for them to fetch.</summary>
    public string? Version
    {
        get => _version;
        internal set => _version = value;
    }

    internal string Folder { get; init; } = Path.Combine(AppContext.BaseDirectory, "release");

    /// <summary>Checks the build and hands it to NATS. Without one, as in a development run, workers are left alone.</summary>
    public async Task PublishAsync(ReleaseStore store, string masterVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var manifestPath = Path.Combine(Folder, ReleaseManifest.FileName);
        if (!File.Exists(manifestPath))
        {
            logger.LogInformation("No release came with this master, so workers are not updated.");
            return;
        }

        try
        {
            var manifest = trust.Read(
                await File.ReadAllBytesAsync(manifestPath, cancellationToken),
                await File.ReadAllTextAsync(Path.Combine(Folder, ReleaseManifest.SignatureName), cancellationToken));
            var worker = manifest.Find(ReleaseManifest.Worker) ?? throw new ReleaseException("The release has no worker.");
            if (!SemVersion.AreSame(manifest.Version, masterVersion))
            {
                throw new ReleaseException($"The release is {manifest.Version}, the master {masterVersion}.");
            }

            await ReleaseTrust.CheckAsync(worker, Path.Combine(Folder, worker.Name), cancellationToken);
            var version = manifest.Version.Split('+')[0];
            await store.PublishAsync(version, Folder, [worker.Name, ReleaseManifest.SignatureName, ReleaseManifest.FileName], cancellationToken);
            Version = version;
            logger.LogInformation("Workers can change to {Version}.", version);
        }
        catch (Exception ex) when (ex is ReleaseException or IOException)
        {
            logger.LogError("The release that came with this master is not given to workers: {Reason}", ex.Message);
        }
    }
}
