using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AgentSwarm.Updater;

/// <summary>Where the installer put things; it registers the service with these.</summary>
internal sealed class UpdaterOptions
{
    public string InstallRoot { get; set; } = "";

    public string DataRoot { get; set; } = "";

    /// <summary>The address the master answers on.</summary>
    public string Url { get; set; } = "http://localhost:5080";
}

/// <summary>
/// Installs the release named in the master's settings in place of the master and the command that run here. Nobody tells it
/// what to install: the master may only start it, and only an administrator changes the settings.
/// </summary>
internal sealed class MasterUpdater(
    UpdaterOptions options,
    ReleaseTrust trust,
    IMasterService service,
    HttpClient http,
    TimeProvider timeProvider,
    ILogger<MasterUpdater> logger)
{
    private string _version = "";

    /// <summary>How long a master has to answer after its start.</summary>
    internal TimeSpan StartTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a folder is waited for that something still holds open.</summary>
    internal TimeSpan MoveTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal Func<string, string?> VersionOf { get; init; } = path => FileVersionInfo.GetVersionInfo(path).ProductVersion;

    /// <summary>The updater's own file; null if it is not to be replaced.</summary>
    internal string? Own { get; init; } = Environment.ProcessPath;

    private string Master => Path.Combine(options.InstallRoot, "Master");

    private string Cli => Path.Combine(options.InstallRoot, "Cli");

    private string Staging => Path.Combine(options.InstallRoot, "Updater", "staging");

    private string StatusPath => Path.Combine(options.DataRoot, "Updater", "status.json");

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var installed = VersionOf(Path.Combine(Master, "AgentSwarm.Master.exe"));
            var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(options.DataRoot, "Master", "appsettings.json")).Build();
            var source = settings["Master:Releases:Source"];
            var database = settings["Master:DatabasePath"];
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(database))
            {
                throw new ReleaseException("The master's settings name no source of releases or no database.");
            }

            var feed = new ReleaseFeed(source, http);
            var manifest = await feed.ReadAsync(trust, cancellationToken);
            _version = manifest.Version.Split('+')[0];
            if (!SemVersion.IsOlder(installed, _version))
            {
                throw new ReleaseException($"The release is {_version}, no newer than the installed {installed}.");
            }

            Report("Downloading");
            Delete(Staging);
            Directory.CreateDirectory(Staging);
            await ExtractAsync(feed, manifest, ReleaseManifest.Master, $"{Master}.new", cancellationToken);
            await ExtractAsync(feed, manifest, ReleaseManifest.Cli, $"{Cli}.new", cancellationToken);
            var updater = await feed.DownloadAsync(manifest, ReleaseManifest.Updater, Staging, cancellationToken);

            await ReplaceMasterAsync(database, cancellationToken);

            // The master runs already; what is left hurts nobody if it has to wait for the next update.
            Report("Replacing the command");
            await SwapAsync(Cli, cancellationToken);
            Delete($"{Cli}.old");
            ReplaceSelf(updater);
            Delete(Staging);
            Report("Done");
        }
        catch (Exception ex)
        {
            Report("Failed", ex.Message);
            throw;
        }
    }

    private async Task ExtractAsync(ReleaseFeed feed, ReleaseManifest manifest, string name, string folder, CancellationToken cancellationToken)
    {
        var archive = await feed.DownloadAsync(manifest, name, Staging, cancellationToken);
        Delete(folder);
        await ZipFile.ExtractToDirectoryAsync(archive, folder, cancellationToken);
    }

    private async Task ReplaceMasterAsync(string database, CancellationToken cancellationToken)
    {
        var backup = Path.Combine(options.DataRoot, "Master", "backup", _version);
        var (saved, swapped) = (false, false);
        try
        {
            Report("Stopping the master");
            service.Stop();
            SaveDatabase(database, backup);
            saved = true;
            Report("Installing");
            await SwapAsync(Master, cancellationToken);
            swapped = true;
            Report("Starting the master");
            service.Start();
            await WaitForMasterAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Version {Version} of the master could not be put in place.", _version);
            Report("Going back");
            if (swapped)
            {
                service.Stop(keepDown: true);
                if (await HasBegunAsync(database, cancellationToken))
                {
                    service.Start();
                    throw new ReleaseException(
                        $"The new version does not answer, but has begun its work, so it was not taken back: {ex.Message} The Application event log says more; the database from before is in {backup}.");
                }

                await MoveAsync(Master, $"{Master}.failed", cancellationToken);
                await MoveAsync($"{Master}.old", Master, cancellationToken);
                if (saved)
                {
                    RestoreDatabase(database, backup);
                }
            }

            service.Start();
            Delete($"{Master}.failed");
            throw new ReleaseException($"The last version is back: {ex.Message}{(swapped ? " The Application event log says more." : "")}");
        }
    }

    /// <summary>
    /// Whether the new version got as far as to do anything but change the database: it may have sent messages and opened pull
    /// requests since, which the database from before would know nothing of. If that cannot be told, it has.
    /// </summary>
    private async Task<bool> HasBegunAsync(string database, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await new SqliteDatabase(database).OpenAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'node_starts'") > 0
                && await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM node_starts WHERE version = @_version", new { _version }) > 0;
        }
        catch (SqliteException ex)
        {
            logger.LogError(ex, "Could not read the master's database.");
            return true;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // The master is off, so its files are at rest; SQLite may have left a log beside the database.
    private static void SaveDatabase(string database, string backup)
    {
        // What an earlier try left is out of date, as the last version went on since.
        Delete(backup);
        Directory.CreateDirectory(backup);
        foreach (var suffix in (string[])["", "-wal", "-shm"])
        {
            if (File.Exists(database + suffix))
            {
                File.Copy(database + suffix, Path.Combine(backup, Path.GetFileName(database) + suffix));
            }
        }

        foreach (var old in new DirectoryInfo(Path.GetDirectoryName(backup)!).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).Skip(2))
        {
            old.Delete(recursive: true);
        }
    }

    private static void RestoreDatabase(string database, string backup)
    {
        foreach (var suffix in (string[])["", "-wal", "-shm"])
        {
            File.Delete(database + suffix);
            var saved = Path.Combine(backup, Path.GetFileName(database) + suffix);
            if (File.Exists(saved))
            {
                File.Copy(saved, database + suffix);
            }
        }
    }

    private async Task WaitForMasterAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                using var health = await http.GetAsync(new Uri($"{options.Url.TrimEnd('/')}/health"), limit.Token);
                using var answer = JsonDocument.Parse(await http.GetStringAsync(new Uri($"{options.Url.TrimEnd('/')}/version"), limit.Token));
                if (health.IsSuccessStatusCode && SemVersion.AreSame(answer.RootElement.GetProperty("version").GetString(), _version))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Not there yet.
            }

            if (started.Elapsed >= StartTimeout)
            {
                throw new ReleaseException($"The new version did not answer {options.Url} within {StartTimeout.TotalSeconds:0} seconds.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    // By names alone, so that there is no master for no longer than a moment.
    private async Task SwapAsync(string folder, CancellationToken cancellationToken)
    {
        Delete($"{folder}.old");
        if (Directory.Exists(folder))
        {
            await MoveAsync(folder, $"{folder}.old", cancellationToken);
        }

        try
        {
            await MoveAsync($"{folder}.new", folder, cancellationToken);
        }
        catch when (Directory.Exists($"{folder}.old") && !Directory.Exists(folder))
        {
            Directory.Move($"{folder}.old", folder);
            throw;
        }
    }

    private async Task MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        Delete(to);
        var started = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && started.Elapsed < MoveTimeout)
            {
                // A program that has just ended, or a virus scanner, may hold a file for a moment.
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
        }
    }

    // A program that runs cannot be written to, but renamed. The next one starts as the new version.
    private void ReplaceSelf(string updater)
    {
        if (Own is not { } own)
        {
            return;
        }

        File.Delete($"{own}.old");
        File.Move(own, $"{own}.old");
        File.Move(updater, own);
    }

    private void Report(string step, string? error = null)
    {
        logger.LogInformation("{Step} {Version} {Error}", step, _version, error);
        Directory.CreateDirectory(Path.GetDirectoryName(StatusPath)!);
        new UpdaterStatus(_version, step, error, timeProvider.GetUtcNow()).Write(StatusPath);
    }

    private static void Delete(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
