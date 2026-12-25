namespace AgentSwarm.IntegrationTests;

/// <summary>Worker settings that run its sessions in the fake herdr-core built next to the tests.</summary>
internal static class FakeHc
{
    /// <param name="folder">Where the fake keeps its log; made if it is not there.</param>
    /// <param name="mode">What its sessions do: <c>FAKE_HC_MODE</c>.</param>
    public static Dictionary<string, string?> Configuration(string folder, string mode = "work") => new()
    {
        ["Hc:Command"] = "dotnet",
        ["Hc:Arguments:0"] = Path.Combine(AppContext.BaseDirectory, "AgentSwarm.FakeHc.dll"),
        ["Hc:Arguments:1"] = Path.Combine(Directory.CreateDirectory(folder).FullName, "hc.log"),
        ["Agents:claude:Environment:FAKE_HC_MODE"] = mode,

        // Not run by the fake, but looked for by the worker.
        ["Agents:claude:Command"] = Path.Combine(AppContext.BaseDirectory, "AgentSwarm.FakeHc.dll"),

        // The fake needs no credentials, but a worker without any is given no tasks.
        ["Agents:claude:Environment:ANTHROPIC_API_KEY"] = "fake-key",
    };
}
