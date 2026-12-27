using AgentSwarm.Cli.Upgrades;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Cli.Masters;

/// <summary>The person's side of installing the master: what can be told without an administrator's rights is told before they are asked for.</summary>
/// <param name="version">The version of this command, which the master is brought to.</param>
/// <param name="user">The person at the terminal: who gives the rights may be somebody else.</param>
internal sealed class MasterCommands(ITerminal terminal, IElevation elevation, MasterPlace place, string version, string user)
{
    public const string InstallCommand = "elevated-install";
    public const string UninstallCommand = "elevated-uninstall";
    public const string SavePointCommand = "elevated-save-point";
    public const string RestorePointCommand = "elevated-restore-point";
    public const string RemovePointsCommand = "elevated-remove-points";

    private readonly string _version = version.Split('+')[0];

    /// <summary>The version of the master on this machine; null if there is none.</summary>
    public string? InstalledVersion => place.Version;

    /// <summary>Keeps the master as it is under this id. It is closed for a moment.</summary>
    public Task SavePointAsync(string id, CancellationToken cancellationToken) =>
        elevation.RunAsync(["master", SavePointCommand, "--point", id], terminal.Write, cancellationToken);

    /// <summary>Puts the master back as it was kept. Safe to repeat for one rollback.</summary>
    public Task RestorePointAsync(string id, string rollback, CancellationToken cancellationToken) =>
        elevation.RunAsync(["master", RestorePointCommand, "--point", id, "--rollback", rollback, "--user", user], terminal.Write, cancellationToken);

    public Task RemovePointsAsync(CancellationToken cancellationToken) =>
        elevation.RunAsync(["master", RemovePointsCommand], terminal.Write, cancellationToken);

    /// <summary>Installs the master, over one there may be.</summary>
    /// <param name="other">Somebody else who is to use it.</param>
    public async Task InstallAsync(ReleaseSource source, ReleaseTrust trust, string? other, CancellationToken cancellationToken)
    {
        if (SemVersion.IsOlder(_version, place.Version))
        {
            throw new CliException($"The master is at version {place.Version!.Split('+')[0]}, newer than this command, {_version}: run agentswarm upgrade.");
        }

        ReleaseManifest manifest;
        try
        {
            manifest = await source.Feed(_version).ReadAsync(trust, cancellationToken);
        }
        catch (ReleaseException ex)
        {
            throw new CliException(ex.Message);
        }

        if (!SemVersion.AreSame(manifest.Version, _version))
        {
            throw new CliException($"{source.Location} has version {manifest.Version}, and this command is {_version}: run agentswarm upgrade first.");
        }

        terminal.Write($"Installing the master {_version} as an administrator.");
        await elevation.RunAsync(
            ["master", InstallCommand, "--version-to-install", _version, "--source", source.Location, "--user", other ?? user], terminal.Write, cancellationToken);
    }

    /// <summary>Brings an installed master to this command's version; does nothing without one.</summary>
    public async Task UpgradeAsync(ReleaseSource source, ReleaseTrust trust, CancellationToken cancellationToken)
    {
        if (place.Version is not { } installed)
        {
            return;
        }

        if (SemVersion.AreSame(installed, _version))
        {
            terminal.Write($"The master is at version {_version} already.");
            return;
        }

        await InstallAsync(source, trust, null, cancellationToken);
    }

    public async Task UninstallAsync(bool removeData, bool yes, CancellationToken cancellationToken)
    {
        var question = removeData
            ? $"Remove the master with its database, the catalog and all tasks in it, and its settings from {place.DataRoot}? They cannot be brought back."
            : $"Remove the master and NATS? The data and the settings stay in {place.DataRoot}.";
        if (!yes && !terminal.Confirm(question))
        {
            throw new CliException("Nothing was removed; --yes answers the question.");
        }

        await elevation.RunAsync(["master", UninstallCommand, .. removeData ? (string[])["--remove-data"] : []], terminal.Write, cancellationToken);
    }
}
