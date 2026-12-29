using System.Text.Json;
using Skipestro.Contracts;

namespace Skipestro.Master.Workers;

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
    /// what a worker is limited to is said for each by its name. One limited to nothing takes all of the catalog.
    /// </summary>
    public bool Serves(string repository, string? workspace) =>
        _repositories.Count + _workspaces.Count == 0
        || (workspace is null ? _repositories.Contains(repository) : _workspaces.Contains(workspace));

    /// <summary>What it lacks of the components needed, each with its problem if it is there but not ready.</summary>
    public IReadOnlyList<string> Lacks(IEnumerable<string> needed) =>
        needed
            .Where(name => !_components.Exists(c => c.Ready && c.Name == name))
            .Select(name => _components.Find(c => c.Name == name) is { } broken ? $"{name} is not ready, {broken.Problem}" : $"no {name}")
            .ToList();

    private static HashSet<string> Names(string json) => (JsonSerializer.Deserialize<List<string>>(json) ?? []).ToHashSet(StringComparer.Ordinal);
}
