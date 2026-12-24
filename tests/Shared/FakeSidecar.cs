using AgentSwarm.Worker;

namespace AgentSwarm.Tests.Shared;

/// <summary>Sidecar settings that start the fake sidecar built next to the tests.</summary>
internal static class FakeSidecar
{
    public static SidecarOptions Options() => new()
    {
        Command = "dotnet",
        Arguments = [Path.Combine(AppContext.BaseDirectory, "AgentSwarm.FakeSidecar.dll")],
        CancelGracePeriod = TimeSpan.FromSeconds(5),
    };

    public static AgentOptions Agent(params (string Name, string Value)[] environment) => new()
    {
        AllowedTools = ["Read", "Write"],
        Environment = environment.ToDictionary(v => v.Name, v => v.Value),
    };

    /// <summary>The same settings as configuration keys, for a host built from configuration.</summary>
    public static Dictionary<string, string?> Configuration() => new()
    {
        ["Sidecar:Command"] = "dotnet",
        ["Sidecar:Arguments:0"] = Path.Combine(AppContext.BaseDirectory, "AgentSwarm.FakeSidecar.dll"),
        ["Agent:AllowedTools:0"] = "Read",
        ["Sidecar:CancelGracePeriod"] = "00:00:05",

        // The fake needs no credentials, but a worker without any is given no tasks.
        ["Agent:Environment:ANTHROPIC_API_KEY"] = "fake-key",
    };
}
