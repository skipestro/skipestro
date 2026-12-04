using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace AgentSwarm.Messaging;

/// <summary>
/// The configuration file of an installed node. The installer keeps it outside the program folder,
/// so that upgrades replace the program but never the settings, and names it in an environment variable.
/// </summary>
public static class NodeConfiguration
{
    /// <summary>The environment variable naming the file.</summary>
    public const string Variable = "AGENTSWARM_CONFIG";

    /// <summary>
    /// Adds the JSON file at <paramref name="path"/> right after the configuration's other JSON files: it
    /// overrides <c>appsettings.json</c>, while environment variables and the command line still override it.
    /// Does nothing without a path; a path to a missing file is an error rather than a node without settings.
    /// </summary>
    public static void AddFile(IConfigurationBuilder configuration, string? path)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"The configuration file '{fullPath}' named by {Variable} does not exist.", fullPath);
        }

        var source = new JsonConfigurationSource { Path = fullPath, Optional = false, ReloadOnChange = false };
        source.ResolveFileProvider();

        var sources = configuration.Sources;
        var after = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is JsonConfigurationSource)
            {
                after = i;
            }
        }

        sources.Insert(after + 1, source);
    }
}
