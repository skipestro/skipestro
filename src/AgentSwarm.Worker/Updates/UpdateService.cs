using System.IO.Compression;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace AgentSwarm.Worker.Updates;

/// <summary>
/// Asks the master every few seconds whether to change to another version, fetches it and ends the worker for
/// <c>start.ps1</c> to start it. The version comes from the master but is only taken with a signature this build trusts.
/// </summary>
public sealed class UpdateService(
    INatsConnection nats,
    ReleaseStore store,
    ReleaseTrust trust,
    WorkerGate gate,
    IOptions<WorkerOptions> options,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<UpdateService> logger,
    Launcher? launcher = null) : BackgroundService
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    // Tens of megabytes, through a tunnel at times.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(15);

    private string? _fetched;
    private Task? _drained;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (launcher is null || !trust.HasKey)
        {
            return;
        }

        await gate.WaitUntilOpenAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await AskAsync(stoppingToken) is { Version: { } version } reply && await PrepareAsync(version, reply.Now, stoppingToken))
                {
                    launcher.SetNext(version);
                    gate.EndWith(Launcher.UpdateExitCode);
                    logger.LogInformation("Restarting as {Version}.", version);
                    lifetime.StopApplication();
                    return;
                }
            }
            catch (NatsException ex)
            {
                logger.LogDebug("The master did not say whether there is an update ({Reason}).", ex.Message);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Could not prepare the update: {Reason}", ex.Message);
            }

            await Task.Delay(options.Value.UpdateInterval, timeProvider, stoppingToken);
        }
    }

    private async Task<UpdateReply> AskAsync(CancellationToken cancellationToken)
    {
        var failure = launcher!.ReadFailure();
        var reply = await nats.RequestAsync(
            Subjects.Update,
            ProtocolJson.Serialize(new UpdateRequest(options.Value.Id, NodeVersion.Current, failure?.Version, failure?.At, failure?.Error)),
            requestSerializer: NatsRawSerializer<byte[]>.Default,
            replySerializer: NatsRawSerializer<byte[]>.Default,
            replyOpts: new NatsSubOpts { Timeout = AnswerTimeout },
            cancellationToken: cancellationToken);
        return ProtocolJson.Deserialize<UpdateReply>(reply.Data ?? []);
    }

    /// <summary>
    /// Fetches the version and stops taking up tasks; true once the worker can end. It goes on asking meanwhile, since
    /// a person may say not to wait for the running task.
    /// </summary>
    private async Task<bool> PrepareAsync(string version, bool now, CancellationToken cancellationToken)
    {
        if (!SemVersion.TryParse(version, out var parsed) || parsed.Text != version || !SemVersion.IsOlder(NodeVersion.Current, version))
        {
            logger.LogWarning("The master names {Version}, which is no newer version than this one.", version);
            return false;
        }

        if (_fetched != version)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(FetchTimeout);
            await FetchAsync(version, limit.Token);
            _fetched = version;
        }

        if (_drained is null)
        {
            logger.LogInformation("Version {Version} is ready; no more tasks are taken up until it runs.", version);
            _drained = gate.DrainAsync();
        }

        if (!now)
        {
            // The executor tells on its next round; no need to wait for the next question.
            await Task.WhenAny(_drained, Task.Delay(options.Value.UpdateInterval, timeProvider, cancellationToken));
        }

        return now || _drained.IsCompleted;
    }

    private async Task FetchAsync(string version, CancellationToken cancellationToken)
    {
        // Beside its final place, so that a folder of that name is always whole.
        var partial = Path.Combine(launcher!.Versions, $"{version}.partial");
        var final = Path.Combine(launcher.Versions, version);
        Delete(partial);
        Directory.CreateDirectory(partial);
        try
        {
            var manifestPath = Path.Combine(partial, ReleaseManifest.FileName);
            var signaturePath = Path.Combine(partial, ReleaseManifest.SignatureName);
            await store.DownloadAsync(version, ReleaseManifest.FileName, manifestPath, cancellationToken);
            await store.DownloadAsync(version, ReleaseManifest.SignatureName, signaturePath, cancellationToken);
            var manifest = trust.Read(
                await File.ReadAllBytesAsync(manifestPath, cancellationToken), await File.ReadAllTextAsync(signaturePath, cancellationToken));

            // Signed all the same, an older release could be passed off as this one.
            var file = SemVersion.AreSame(manifest.Version, version) ? manifest.Find(ReleaseManifest.Worker) : null;
            if (file is null)
            {
                throw new ReleaseException($"The release offered as {version} is {manifest.Version} or has no worker.");
            }

            var archive = Path.Combine(partial, file.Name);
            await store.DownloadAsync(version, file.Name, archive, cancellationToken);
            await ReleaseTrust.CheckAsync(file, archive, cancellationToken);
            await ZipFile.ExtractToDirectoryAsync(archive, Path.Combine(partial, "app"), cancellationToken);
            Delete(final);
            Directory.Move(Path.Combine(partial, "app"), final);
        }
        finally
        {
            Delete(partial);
        }
    }

    private static void Delete(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
