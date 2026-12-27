using AgentSwarm.Forges;
using AgentSwarm.Master.Forges;

namespace AgentSwarm.Master.Tests;

/// <summary>A forge registry over the given repositories; none for a catalog without forges.</summary>
/// <param name="repositories">The repositories, each on the forge its catalog entry names.</param>
/// <param name="watchers">The watchers by forge, for tests that run the service.</param>
internal sealed class FakeForges(IReadOnlyList<ForgeRepository> repositories, IReadOnlyDictionary<string, IForgeWatcher>? watchers = null) : IForgeRegistry
{
    public IReadOnlyList<ForgeRepository> Repositories => repositories;

    public IReadOnlyList<ConnectedForge> Forges { get; } = [.. repositories
        .GroupBy(r => r.Catalog.Forge!)
        .Select(g => new ConnectedForge(g.Key, watchers?[g.Key]!, [.. g]))];

    public ForgeRepository? Find(string name) => repositories.FirstOrDefault(r => r.Name == name);
}
