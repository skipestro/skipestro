using AgentSwarm.Forges;
using AgentSwarm.Master.Catalog;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>A catalog repository that lives on a forge, with the adapters to reach it.</summary>
public sealed record ForgeRepository(string Name, CatalogRepository Catalog, string Project, IIssueTracker Issues, IForge Forge);

/// <summary>A configured forge with the catalog repositories on it, at least one. It stays the same object while nothing about it changes.</summary>
public sealed record ConnectedForge(string Name, IForgeWatcher Watcher, IReadOnlyList<ForgeRepository> Repositories);

/// <summary>Hands out the issue trackers and forges of the catalog's repositories, as the catalog is when asked.</summary>
public interface IForgeRegistry
{
    /// <summary>The catalog repositories that live on a forge.</summary>
    IReadOnlyList<ForgeRepository> Repositories { get; }

    /// <summary>The forges that have catalog repositories.</summary>
    IReadOnlyList<ConnectedForge> Forges { get; }

    /// <summary>The repository by catalog name, or null if it is not on a forge.</summary>
    ForgeRepository? Find(string name);

    /// <summary>A configured forge by its name, also one without repositories; null if there is none.</summary>
    IForge? FindForge(string name);
}

/// <summary>Connects to every configured forge, through the factory of its type, and anew when its settings change.</summary>
public sealed class ForgeRegistry(ICatalog catalog, IOptions<MasterOptions> options, IEnumerable<IForgeFactory> factories, ILogger<ForgeRegistry> logger)
    : IForgeRegistry, IDisposable
{
    private readonly Dictionary<string, IForgeFactory> _factories = factories.ToDictionary(f => f.Type, StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    // One no longer wanted may still be in use, so all are closed together at the end; settings change seldom enough.
    private readonly List<ForgeConnection> _opened = [];
    private Dictionary<string, (ForgeOptions Settings, ForgeConnection Connection)> _connections = new(StringComparer.Ordinal);
    private Known? _known;

    public IReadOnlyList<ConnectedForge> Forges => Now().Forges;

    public IReadOnlyList<ForgeRepository> Repositories => [.. Now().Repositories.Values];

    public ForgeRepository? Find(string name) => Now().Repositories.GetValueOrDefault(name);

    public IForge? FindForge(string name) => Now().Connected.GetValueOrDefault(name);

    public void Dispose()
    {
        lock (_lock)
        {
            _opened.ForEach(c => c.Dispose());
            _opened.Clear();
        }
    }

    private Known Now()
    {
        lock (_lock)
        {
            var content = catalog.Current;
            return _known is { } known && ReferenceEquals(known.Content, content) ? known : _known = Connect(content);
        }
    }

    private Known Connect(CatalogContent content)
    {
        var connections = new Dictionary<string, (ForgeOptions Settings, ForgeConnection Connection)>(StringComparer.Ordinal);
        foreach (var (name, forge) in content.Forges)
        {
            if (_connections.TryGetValue(name, out var open) && ReferenceEquals(open.Settings, forge))
            {
                connections[name] = open;
            }
            else if (_factories.TryGetValue(forge.Type, out var factory))
            {
                var connection = factory.Connect(new ForgeSettings(forge.Url, forge.Token, options.Value.IssuePollInterval, options.Value.PullRequestPollInterval, forge.AppId));
                _opened.Add(connection);
                connections[name] = (forge, connection);
            }
            else
            {
                // The catalog takes none such, so an adapter went with a change of the master's version.
                logger.LogError("Forge {Forge} is of type {Type}, for which there is no adapter; it is not followed.", name, forge.Type);
            }
        }

        _connections = connections;
        var repositories = content.Repositories
            .Where(r => !string.IsNullOrEmpty(r.Value.Forge) && !string.IsNullOrEmpty(r.Value.Project) && connections.ContainsKey(r.Value.Forge))
            .Select(r => new ForgeRepository(r.Key, r.Value, r.Value.Project!, connections[r.Value.Forge!].Connection.Issues, connections[r.Value.Forge!].Connection.Forge))
            .ToDictionary(r => r.Name, StringComparer.Ordinal);
        var before = _known?.Forges ?? [];
        var forges = repositories.Values
            .GroupBy(r => r.Catalog.Forge!, StringComparer.Ordinal)
            .Select(g => new ConnectedForge(g.Key, connections[g.Key].Connection.Watcher, [.. g.OrderBy(r => r.Name, StringComparer.Ordinal)]))
            .Select(f => before.FirstOrDefault(b => b.Name == f.Name && b.Watcher == f.Watcher && b.Repositories.SequenceEqual(f.Repositories)) ?? f)
            .ToList();
        return new Known(content, forges, repositories, connections.ToDictionary(c => c.Key, c => c.Value.Connection.Forge, StringComparer.Ordinal));
    }

    private sealed record Known(CatalogContent Content, IReadOnlyList<ConnectedForge> Forges, IReadOnlyDictionary<string, ForgeRepository> Repositories, IReadOnlyDictionary<string, IForge> Connected);
}
