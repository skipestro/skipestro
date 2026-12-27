using System.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace AgentSwarm.Cli.Masters;

/// <summary>Where the master of this machine is installed, as deploy/install-master.ps1 has it by default.</summary>
internal sealed record MasterPlace(string InstallRoot, string DataRoot)
{
    public static MasterPlace Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AgentSwarm"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AgentSwarm"));

    internal Func<string, string?> VersionOf { get; init; } = path => FileVersionInfo.GetVersionInfo(path).ProductVersion;

    public string Folder => Path.Combine(InstallRoot, "Master");

    public string Program => Path.Combine(Folder, "AgentSwarm.Master.exe");

    /// <summary>Readable only for administrators.</summary>
    public string Settings => Path.Combine(DataRoot, "Master", "appsettings.json");

    /// <summary>The version of the master's program; null if there is none.</summary>
    public string? Version => File.Exists(Program) ? VersionOf(Program) : null;

    /// <summary>The master's database, if there is one. Takes an administrator's rights, as <see cref="Setting"/> does.</summary>
    public string? Database => Setting("Master:DatabasePath") is { } path && File.Exists(path) ? path : null;

    public string? Setting(string name) => File.Exists(Settings) ? new ConfigurationBuilder().AddJsonFile(Settings).Build()[name] : null;
}
