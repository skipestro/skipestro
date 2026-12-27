using System.Diagnostics;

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
}
