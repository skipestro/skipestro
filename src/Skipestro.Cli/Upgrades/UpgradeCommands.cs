using System.IO.Compression;
using Skipestro.Cli.Masters;
using Skipestro.Cli.RestorePoints;
using Skipestro.HerdrMods;
using Skipestro.Messaging.Releases;

namespace Skipestro.Cli.Upgrades;

/// <summary>This command as it is installed.</summary>
/// <param name="Folder">The folder it runs from.</param>
/// <param name="Version">Its version.</param>
internal sealed record InstalledCommand(string Folder, string Version)
{
    public string Program => Path.Combine(Folder, OperatingSystem.IsWindows() ? "skipestro.exe" : "skipestro");
}

/// <summary>
/// Brings what is installed here to one version. The command goes first, and its next version does the rest: whatever is installed
/// follows the version of the command, so an upgrade that was cut short goes on when it is run again.
/// </summary>
internal sealed class UpgradeCommands(
    ITerminal terminal,
    IPrograms programs,
    InstalledCommand command,
    CliSettings settings,
    ReleaseTrust trust,
    HttpClient http,
    Func<CancellationToken, Task<string?>> masterVersion,
    MasterCommands master,
    DashboardInstaller dashboard,
    RestorePointCommands restorePoints,
    MasterSource masterSource)
{
    /// <summary>Copies the command from the folder it runs from to where it is to stay.</summary>
    public void Install(string target, string? source)
    {
        var origin = Path.TrimEndingDirectorySeparator(Path.GetFullPath(command.Folder));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (string.Equals(origin, full, StringComparison.OrdinalIgnoreCase))
        {
            throw new CliException($"This is the command in {full} already; run the one of another build.");
        }

        var folder = new ProgramFolder(full);
        using (folder.Lock())
        {
            folder.Fill(origin);
            folder.Replace();
        }

        if (source is not null)
        {
            settings.SaveSource(new ReleaseSource(source, http).Location);
        }

        terminal.Write($"Installed skipestro {Brief(command.Version)} into {full}.");
    }

    public async Task ListAsync(string? source, CancellationToken cancellationToken)
    {
        terminal.Write($"skipestro  {Brief(command.Version)}");
        terminal.Write($"master      {(await masterVersion(cancellationToken) is { } answered ? Brief(answered) : "does not answer")}");
        terminal.Write($"dashboard   {(dashboard.Revision is not { } revision ? "not installed" : revision == HerdrMod.Revision ? "up to date" : "of another version")}");

        var from = Source(source);
        var versions = await GuardAsync(() => from.ListAsync(trust, cancellationToken));
        terminal.Write($"Versions in {from.Location}:");
        foreach (var version in versions)
        {
            var note = SemVersion.AreSame(version, command.Version) ? "  installed" : SemVersion.IsOlder(version, command.Version) ? "" : "  newer";
            terminal.Write($"  {version}{note}");
        }
    }

    /// <param name="restorePoint">Keep the whole swarm as it is first, to be able to go back.</param>
    /// <param name="yes">Do not ask before that.</param>
    /// <returns>The exit code of the next version, which did the rest, or 0.</returns>
    public async Task<int> UpgradeAsync(
        string? version, string? source, IReadOnlyList<string> further, CancellationToken cancellationToken, bool restorePoint = false, bool yes = false)
    {
        restorePoints.CheckFinished();
        var from = Source(source);
        if (version is not null && !SemVersion.TryParse(version, out _))
        {
            throw new CliException($"'{version}' is no version such as 0.112.0.");
        }

        var feed = from.Feed(version?.Split('+')[0]);
        var manifest = await GuardAsync(() => feed.ReadAsync(trust, cancellationToken));
        var next = manifest.Version.Split('+')[0];
        if (version is not null && !SemVersion.AreSame(version, next))
        {
            throw new CliException($"{from.Location} has version {next}, not {version}.");
        }

        if (SemVersion.IsOlder(next, command.Version))
        {
            throw new CliException(
                $"Version {next} is older than this command, {Brief(command.Version)}. Databases do not go back to an older version, so nothing was changed.");
        }

        if (!SemVersion.AreSame(next, command.Version))
        {
            var closed = restorePoint ? await restorePoints.SaveAsync(yes, cancellationToken) : [];
            try
            {
                await ReplaceAsync(feed, manifest, cancellationToken);
                return await programs.RunHereAsync(command.Program, ["upgrade", next, "--source", from.Location, .. further], cancellationToken);
            }
            finally
            {
                // Only now, as they follow the master's version by themselves.
                await restorePoints.StartAsync(closed);
            }
        }

        if (restorePoint)
        {
            throw new CliException($"This command is at version {next} already, so there is nothing to make a restore point for.");
        }

        terminal.Write($"The command is at version {next}.");
        await master.UpgradeAsync(from, trust, cancellationToken);

        // The one in use, not one named for this time only.
        if (settings.ReadSource() is not null)
        {
            await masterSource.TellAsync(cancellationToken);
        }

        // Last, as it shows what the master answers.
        if (dashboard.Revision is not null)
        {
            await dashboard.InstallAsync(cancellationToken);
        }

        return 0;
    }

    private async Task ReplaceAsync(ReleaseFeed feed, ReleaseManifest manifest, CancellationToken cancellationToken)
    {
        var folder = new ProgramFolder(command.Folder);
        using (folder.Lock())
        {
            var download = Directory.CreateTempSubdirectory("skipestro-").FullName;
            try
            {
                terminal.Write($"Fetching version {manifest.Version.Split('+')[0]}...");
                var archive = await GuardAsync(() => feed.DownloadAsync(manifest, ReleaseManifest.Cli, download, cancellationToken));
                Clear(folder.Next);
                await ZipFile.ExtractToDirectoryAsync(archive, folder.Next, cancellationToken);
            }
            finally
            {
                Directory.Delete(download, recursive: true);
            }

            folder.Replace();
        }
    }

    public Task InstallMasterAsync(string? source, string? user, CancellationToken cancellationToken) =>
        master.InstallAsync(Source(source), trust, user, cancellationToken);

    private ReleaseSource Source(string? given) => new(SourceCommands.Resolve(settings, given), http);

    private static void Clear(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (ReleaseException ex)
        {
            throw new CliException(ex.Message);
        }
    }

    private static string Brief(string version) => version.Split('+')[0];
}
