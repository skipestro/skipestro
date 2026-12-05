using System.Reflection;

namespace AgentSwarm.Messaging;

/// <summary>
/// The version of the running node: what deploy/publish.ps1 stamped on the build, the commit after a '+'
/// (<c>0.35.1+3136ae0…</c>); an ordinary build is 1.0.0 with its commit.
/// </summary>
public static class NodeVersion
{
    public static string Current { get; } =
        typeof(NodeVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    /// <summary>A version to read at a glance: the commit cut to seven characters, <c>0.35.1+3136ae0</c>.</summary>
    public static string Brief(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 || version.Length - plus - 1 <= 7 ? version : version[..(plus + 8)];
    }
}
