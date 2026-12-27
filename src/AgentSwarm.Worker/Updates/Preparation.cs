using System.Diagnostics;
using System.IO.Compression;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Microsoft.Data.Sqlite;
using NATS.Client.Core;

namespace AgentSwarm.Worker.Updates;

/// <summary>
/// Gets a version ready beside the one in use, whose worker may be running a task meanwhile: fetches it, takes it only with a
/// signature this build trusts, and has it try itself (<see cref="SelfCheck"/>) on a copy of the database.
/// </summary>
public sealed class Preparation(INatsConnection nats, ReleaseStore store, ReleaseTrust trust, SqliteDatabase database, string root, string? natsKeyPath = null)
{
    /// <summary>The argument that runs a preparation, followed by the version and the installation's folder.</summary>
    public const string Command = "prepare";

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(2);

    private readonly string _versions = Path.Combine(root, "versions");

    internal string Program { get; init; } = "AgentSwarm.Worker.exe";

    /// <summary>Further environment variables for the version that is tried.</summary>
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>The folder of the version in use, which stays.</summary>
    internal string Own { get; init; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <exception cref="ReleaseException">The version cannot be used.</exception>
    public async Task RunAsync(string version, CancellationToken cancellationToken)
    {
        if (!SemVersion.TryParse(version, out var parsed) || parsed.Text != version || SemVersion.IsOlder(version, NodeVersion.Current))
        {
            throw new ReleaseException($"{version} is older than this worker's version, {NodeVersion.Brief(NodeVersion.Current)}.");
        }

        var folder = Path.Combine(_versions, version);
        if (Same(folder, Own))
        {
            return;
        }

        // One the master lost the connection to may still be at it.
        await using var turn = await WaitForTurnAsync(cancellationToken);
        foreach (var other in Directory.GetDirectories(_versions))
        {
            if (!Same(other, folder) && !Same(other, Own))
            {
                Delete(other);
            }
        }

        if (!Directory.Exists(folder))
        {
            await nats.ConnectAsync().AsTask().WaitAsync(cancellationToken);
            await FetchAsync(version, folder, cancellationToken);
        }

        try
        {
            await CheckAsync(folder, cancellationToken);
        }
        catch (ReleaseException)
        {
            // A version that is there is one that passed.
            Delete(folder);
            throw;
        }
    }

    private async Task<FileStream> WaitForTurnAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(root, "prepare.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    private async Task FetchAsync(string version, string folder, CancellationToken cancellationToken)
    {
        // Beside its final place, so that a folder of that name is always whole.
        var partial = $"{folder}.partial";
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
            Directory.Move(Path.Combine(partial, "app"), folder);
        }
        finally
        {
            Delete(partial);
        }
    }

    private async Task CheckAsync(string folder, CancellationToken cancellationToken)
    {
        var trial = Path.Combine(root, "check");
        Delete(trial);
        Directory.CreateDirectory(trial);
        try
        {
            var copy = Path.Combine(trial, "worker.db");
            await using (var source = await database.OpenAsync(cancellationToken))
            await using (var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString()))
            {
                // SQLite's own way, which takes a whole copy while the worker writes.
                await target.OpenAsync(cancellationToken);
                source.BackupDatabase(target);
            }

            var start = new ProcessStartInfo(Path.Combine(folder, Program), [SelfCheck.Command])
            {
                WorkingDirectory = folder,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var (name, value) in Environment)
            {
                start.Environment[name] = value;
            }

            start.Environment[$"{WorkerOptions.Section}__{nameof(WorkerOptions.DatabasePath)}"] = copy;
            if (natsKeyPath is not null)
            {
                // It would look for the key next to the copy, and NATS lets in only this one.
                start.Environment[$"{WorkerOptions.Section}__{nameof(WorkerOptions.NatsKeyPath)}"] = natsKeyPath;
            }

            await RunCheckAsync(start, cancellationToken);
        }
        finally
        {
            Delete(trial);
        }
    }

    private static async Task RunCheckAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(CheckTimeout);
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ReleaseException($"The new version could not be started: {ex.Message}");
        }

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                throw new ReleaseException($"The new version did not finish its check within {CheckTimeout.TotalMinutes:0} minutes.");
            }

            if (process.ExitCode != 0)
            {
                var said = $"{await error}\n{await output}".Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                throw new ReleaseException($"The new version failed its check: {said.LastOrDefault() ?? $"it ended with exit code {process.ExitCode}."}");
            }
        }
    }

    private static bool Same(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static void Delete(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
