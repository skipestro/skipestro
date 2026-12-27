namespace AgentSwarm.Contracts;

/// <summary>
/// The file with the key every caller of the master's API sends as a bearer token. Who may read the file may use the API: the
/// rights on its folder are all there is to letting a person in.
/// </summary>
public static class ApiKeyFile
{
    /// <summary>The authentication scheme the key is sent with.</summary>
    public const string Scheme = "Bearer";

    /// <summary>Where an installed master has it. The panel in Herdr (<c>master.js</c>) and the installer name the same path.</summary>
    public static string InstalledPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AgentSwarm", "Access", "api-key");
}
