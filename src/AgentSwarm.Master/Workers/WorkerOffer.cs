using System.Text.Json;
using AgentSwarm.Contracts;

namespace AgentSwarm.Master.Workers;

/// <summary>What a worker registered with, to tell whether it can take a task.</summary>
internal sealed class WorkerOffer(string repositories, string components)
{
    private readonly HashSet<string> _repositories = (JsonSerializer.Deserialize<List<string>>(repositories) ?? []).ToHashSet(StringComparer.Ordinal);
    private readonly List<WorkerComponent> _components = JsonSerializer.Deserialize<List<WorkerComponent>>(components) ?? [];

    /// <summary>The agent of that name, ready or not; a tool of the same name is none.</summary>
    public WorkerComponent? Agent(string name) => _components.Find(c => c.Kind == WorkerComponent.AgentKind && c.Name == name);

    public bool Runs(string agent) => Agent(agent) is { Ready: true };

    public bool Serves(IEnumerable<string> names) => names.All(_repositories.Contains);

    /// <summary>What it lacks of the components needed, each with its problem if it is there but not ready.</summary>
    public IReadOnlyList<string> Lacks(IEnumerable<string> needed) =>
        needed
            .Where(name => !_components.Exists(c => c.Ready && c.Name == name))
            .Select(name => _components.Find(c => c.Name == name) is { } broken ? $"{name} is not ready, {broken.Problem}" : $"no {name}")
            .ToList();
}
