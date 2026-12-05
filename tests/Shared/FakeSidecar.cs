using AgentSwarm.Worker;

namespace AgentSwarm.Tests.Shared;

/// <summary>Sidecar settings that start the fake sidecar built next to the tests.</summary>
internal static class FakeSidecar
{
    public static SidecarOptions Options() => new()
    {
        Command = "dotnet",
        Arguments = [Path.Combine(AppContext.BaseDirectory, "AgentSwarm.FakeSidecar.dll")],
        AllowedTools = ["Read", "Write"],
        CancelGracePeriod = TimeSpan.FromSeconds(5),
    };

    /// <summary>The same settings as configuration keys, for a host built from configuration.</summary>
    public static Dictionary<string, string?> Configuration() => new()
    {
        ["Sidecar:Command"] = "dotnet",
        ["Sidecar:Arguments:0"] = Path.Combine(AppContext.BaseDirectory, "AgentSwarm.FakeSidecar.dll"),
        ["Sidecar:AllowedTools:0"] = "Read",
        ["Sidecar:CancelGracePeriod"] = "00:00:05",

        // The fake needs no credentials, but a worker without any is given no tasks.
        ["Sidecar:Environment:ANTHROPIC_API_KEY"] = "fake-key",
    };
}
