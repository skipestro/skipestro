using System.Text.Json;
using AgentSwarm.Contracts;

namespace AgentSwarm.Master.Workers;

/// <summary>What a worker registered with, to tell whether it can take a task.</summary>
internal sealed class WorkerOffer(string repositories, string workspaces, string components)
{
    private readonly HashSet<string> _repositories = Names(repositories);
    private readonly HashSet<string> _workspaces = Names(workspaces);
    private readonly List<WorkerComponent> _components = JsonSerializer.Deserialize<List<WorkerComponent>>(components) ?? [];

    /// <summary>The agent of that name, ready or not; a tool of the same name is none.</summary>
    public WorkerComponent? Agent(string name) => _components.Find(c => c.Kind == WorkerComponent.AgentKind && c.Name == name);

    public bool Runs(string agent) => Agent(agent) is { Ready: true };

    /// <summary>
    /// Whether it takes tasks on the workspace, or without one on the repository alone. One does not follow from the other:
    /// what a worker may work on is said for each by its name.
    /// </summary>
    public bool Serves(string repository, string? workspace) =>
        workspace is null ? _repositories.Contains(repository) : _workspaces.Contains(workspace);

    /// <summary>What it lacks of the components needed, each with its problem if it is there but not ready.</summary>
    public IReadOnlyList<string> Lacks(IEnumerable<string> needed) =>
        needed
            .Where(name => !_components.Exists(c => c.Ready && c.Name == name))
            .Select(name => _components.Find(c => c.Name == name) is { } broken ? $"{name} is not ready, {broken.Problem}" : $"no {name}")
            .ToList();

    private static HashSet<string> Names(string json) => (JsonSerializer.Deserialize<List<string>>(json) ?? []).ToHashSet(StringComparer.Ordinal);
}
