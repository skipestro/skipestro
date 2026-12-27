using System.Diagnostics;
using System.IO.Compression;
using AgentSwarm.Cli.Upgrades;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace AgentSwarm.Cli.Masters;

/// <summary>
/// What takes an administrator's rights: puts a version of the master in place of the one that runs here, and the last one back
/// if that fails. The release is fetched and checked by whoever has these rights, into a folder others cannot write to.
/// </summary>
/// <param name="report">Tells the person how far it has come.</param>
internal sealed class MasterInstallation(
    MasterPlace place, ReleaseTrust trust, IMasterService service, IInstallScript script, Action<string> report)
{
    /// <summary>How long a folder is waited for that something still holds open.</summary>
    internal TimeSpan MoveTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private string Old => $"{place.Folder}.old";

    /// <param name="version">The version to install, that of this command.</param>
    /// <param name="user">Who may use the master, besides those let in before.</param>
    public Task InstallAsync(string version, ReleaseSource source, string user) => StageAsync(place, async staging =>
    {
        var current = place.Version;
        if (SemVersion.IsOlder(version, current))
        {
            throw new CliException($"The installed master, {Brief(current!)}, is newer than {version}. Nothing was changed.");
        }

        var database = place.Database;
        if (database is not null && await NewerThanAsync(database, version) is { } newer)
        {
            throw new CliException($"Version {newer} has worked with the database in {database}, which {version} may not understand. Nothing was changed.");
        }

        report($"Fetching version {version} of the master.");
        var feed = source.Feed(version);
        var manifest = await feed.ReadAsync(trust, CancellationToken.None);
        if (!SemVersion.AreSame(manifest.Version, version))
        {
            throw new CliException($"{source.Location} has version {manifest.Version}, not {version}. Nothing was changed.");
        }

        var archive = await feed.DownloadAsync(manifest, ReleaseManifest.Master, staging, CancellationToken.None);
        var build = Path.Combine(staging, "master");
        await ZipFile.ExtractToDirectoryAsync(archive, build);
        File.Delete(archive);

        List<string> arguments = ["-Source", build, "-User", user];
        if (source.ForMaster is { } releases)
        {
            arguments.AddRange(["-Releases", releases]);
        }

        if (current is null)
        {
            await script.RunAsync(staging, arguments, report);
        }
        else
        {
            await ReplaceAsync(version, current, database, () => script.RunAsync(staging, arguments, report));
        }
    });

    public Task UninstallAsync(bool removeData) =>
        StageAsync(place, staging => script.RunAsync(staging, removeData ? ["-Uninstall", "-RemoveData"] : ["-Uninstall"], report));

    /// <summary>Gives what runs as an administrator a folder that others cannot write to.</summary>
    internal static async Task StageAsync(MasterPlace place, Func<string, Task> run)
    {
        var staging = Path.Combine(place.InstallRoot, "Setup");
        Delete(staging);
        Directory.CreateDirectory(staging);
        try
        {
            await run(staging);
        }
        catch (ReleaseException ex)
        {
            throw new CliException(ex.Message);
        }
        finally
        {
            Delete(staging);
            if (!Directory.EnumerateFileSystemEntries(place.InstallRoot).Any())
            {
                Directory.Delete(place.InstallRoot);
            }
        }
    }

    private async Task ReplaceAsync(string version, string current, string? database, Func<Task> install)
    {
        var backup = Path.Combine(place.DataRoot, "Master", "backup", version);
        var (saved, moved) = (false, false);
        try
        {
            report("Stopping the master.");
            service.Stop();
            if (database is not null)
            {
                // What an earlier try left is out of date, as the last version went on since.
                Delete(backup);
                DatabaseFiles.Save(database, backup);
                foreach (var old in new DirectoryInfo(Path.GetDirectoryName(backup)!).GetDirectories().OrderByDescending(d => d.CreationTimeUtc).Skip(2))
                {
                    old.Delete(recursive: true);
                }

                saved = true;
            }

            await MoveAsync(place.Folder, Old);
            moved = true;
            await install();
            Delete(Old);
        }
        catch (Exception ex)
        {
            if (!moved)
            {
                service.Start();
                throw new CliException($"The master goes on as it was: {ex.Message}");
            }

            report("Going back to the last version.");
            service.Stop(keepDown: true);

            // Installed over itself, a version has begun long ago, and there is no older database to go back to.
            var same = SemVersion.AreSame(version, current);
            if (!same && database is not null && await HasBegunAsync(database, version))
            {
                service.Start();
                throw new CliException(
                    $"Version {version} has begun its work, so it was not taken back: {ex.Message} The Application event log may say more"
                    + (saved ? $"; the database from before is in {backup}." : "."));
            }

            var failed = $"{place.Folder}.failed";
            if (Directory.Exists(place.Folder))
            {
                await MoveAsync(place.Folder, failed);
            }

            await MoveAsync(Old, place.Folder);
            if (saved && !same)
            {
                DatabaseFiles.Restore(database!, backup);
            }

            service.Start();
            Delete(failed);
            throw new CliException($"The last version, {Brief(current)}, is back: {ex.Message} The Application event log may say more.");
        }
    }

    /// <summary>A newer version than the given one that has worked with the database, if any has.</summary>
    private static Task<string?> NewerThanAsync(string database, string version) => ReadStartsAsync(
        database, started => started.FirstOrDefault(s => SemVersion.IsOlder(version, s)));

    /// <summary>
    /// Whether the new version got as far as to do anything but change the database: it may have sent messages and opened pull
    /// requests since, which the database from before would know nothing of. If that cannot be told, it has.
    /// </summary>
    private static async Task<bool> HasBegunAsync(string database, string version)
    {
        try
        {
            return await ReadStartsAsync(database, started => started.Contains(version));
        }
        catch (SqliteException)
        {
            return true;
        }
    }

    private static async Task<T> ReadStartsAsync<T>(string database, Func<List<string>, T> read)
    {
        try
        {
            await using var connection = await new SqliteDatabase(database).OpenAsync(CancellationToken.None);
            var known = await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'node_starts'") > 0;
            return read(known ? [.. await connection.QueryAsync<string>("SELECT version FROM node_starts")] : []);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private async Task MoveAsync(string from, string to)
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
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
        }
    }

    private static void Delete(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Brief(string version) => version.Split('+')[0];
}
