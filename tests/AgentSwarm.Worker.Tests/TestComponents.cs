using AgentSwarm.Worker.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

/// <summary>A folder of components for tests, empty at first.</summary>
internal sealed class TestComponents : IDisposable
{
    public string Folder { get; } = Directory.CreateTempSubdirectory("agentswarm-components-").FullName;

    /// <summary>Puts a component there, with the lines of its check if it has one.</summary>
    public void Add(string name, params string[] check)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "component.json"), """{ "description": "For tests" }""");
        if (check.Length > 0)
        {
            File.WriteAllLines(Path.Combine(folder, "check.ps1"), check);
        }
    }

    public ComponentChecker Checker(HcOptions? hc = null, TimeSpan? timeout = null) => new(
        Options.Create(new WorkerOptions { ComponentsPath = Folder, ComponentCheckTimeout = timeout ?? TimeSpan.FromSeconds(30) }),
        Options.Create(hc ?? new HcOptions()),
        NullLogger<ComponentChecker>.Instance);

    public void Dispose() => Directory.Delete(Folder, recursive: true);
}
