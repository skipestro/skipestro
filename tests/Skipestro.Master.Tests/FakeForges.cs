using Skipestro.Forges;
using Skipestro.Master.Forges;

namespace Skipestro.Master.Tests;

/// <summary>A forge registry over the given repositories; none for a catalog without forges.</summary>
/// <param name="repositories">The repositories, each on the forge its catalog entry names.</param>
/// <param name="watchers">The watchers by forge, for tests that run the service.</param>
internal sealed class FakeForges(IReadOnlyList<ForgeRepository> repositories, IReadOnlyDictionary<string, IForgeWatcher>? watchers = null) : IForgeRegistry
{
    private IReadOnlyList<ForgeRepository> _repositories = repositories;

    public IReadOnlyList<ForgeRepository> Repositories => _repositories;

    public IReadOnlyList<ConnectedForge> Forges { get; private set; } = Grouped(repositories, watchers);

    public ForgeRepository? Find(string name) => _repositories.FirstOrDefault(r => r.Name == name);

    /// <summary>Forges that need no repository in the catalog.</summary>
    public Dictionary<string, IForge> Connected { get; } = [];

    public IForge? FindForge(string name) => Connected.GetValueOrDefault(name) ?? _repositories.FirstOrDefault(r => r.Catalog.Forge == name)?.Forge;

    /// <summary>Changes the repositories, as the catalog does while the master runs.</summary>
    public void Set(IReadOnlyList<ForgeRepository> now) => (_repositories, Forges) = (now, Grouped(now, watchers));

    private static IReadOnlyList<ConnectedForge> Grouped(IReadOnlyList<ForgeRepository> repositories, IReadOnlyDictionary<string, IForgeWatcher>? watchers) =>
        [.. repositories.GroupBy(r => r.Catalog.Forge!).Select(g => new ConnectedForge(g.Key, watchers?[g.Key]!, [.. g]))];
}
