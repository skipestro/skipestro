using AgentSwarm.Forges;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>A catalog repository that lives on a forge, with the adapters to reach it.</summary>
public sealed record ForgeRepository(string Name, CatalogRepository Catalog, string Project, IIssueTracker Issues, IForge Forge);

/// <summary>A configured forge with the catalog repositories on it, at least one.</summary>
public sealed record ConnectedForge(string Name, IForgeWatcher Watcher, IReadOnlyList<ForgeRepository> Repositories);

/// <summary>Hands out the issue trackers and forges of the catalog's repositories.</summary>
public interface IForgeRegistry
{
    /// <summary>The catalog repositories that live on a forge.</summary>
    IReadOnlyList<ForgeRepository> Repositories { get; }

    /// <summary>The forges that have catalog repositories.</summary>
    IReadOnlyList<ConnectedForge> Forges { get; }

    /// <summary>The repository by catalog name, or null if it is not on a forge.</summary>
    ForgeRepository? Find(string name);
}

/// <summary>Connects to every configured forge, through the factory of its type.</summary>
public sealed class ForgeRegistry : IForgeRegistry, IDisposable
{
    private readonly Dictionary<string, ForgeConnection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ForgeRepository> _repositories = new(StringComparer.Ordinal);

    public ForgeRegistry(IOptions<MasterOptions> options, IEnumerable<IForgeFactory> factories)
    {
        ArgumentNullException.ThrowIfNull(options);
        var types = factories.ToDictionary(f => f.Type, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, forge) in options.Value.Forges)
        {
            if (!types.TryGetValue(forge.Type, out var factory))
            {
                throw new InvalidOperationException($"Forge '{name}' is of type '{forge.Type}'; supported: {string.Join(", ", types.Keys.Order(StringComparer.Ordinal))}.");
            }

            _connections[name] = factory.Connect(new ForgeSettings(forge.Url, forge.Token, options.Value.IssuePollInterval, options.Value.PullRequestPollInterval));
        }

        foreach (var (name, repository) in options.Value.Repositories)
        {
            if (string.IsNullOrEmpty(repository.Forge))
            {
                continue;
            }

            if (!_connections.TryGetValue(repository.Forge, out var connection))
            {
                throw new InvalidOperationException($"Repository '{name}' refers to forge '{repository.Forge}', which is not configured.");
            }

            if (string.IsNullOrEmpty(repository.Project))
            {
                throw new InvalidOperationException($"Repository '{name}' is on forge '{repository.Forge}' but names no project.");
            }

            _repositories[name] = new ForgeRepository(name, repository, repository.Project, connection.Issues, connection.Forge);
        }

        Forges = [.. _repositories.Values
            .GroupBy(r => r.Catalog.Forge!, StringComparer.Ordinal)
            .Select(g => new ConnectedForge(g.Key, _connections[g.Key].Watcher, [.. g]))];
    }

    public IReadOnlyList<ConnectedForge> Forges { get; }

    public IReadOnlyList<ForgeRepository> Repositories => [.. _repositories.Values];

    public ForgeRepository? Find(string name) => _repositories.GetValueOrDefault(name);

    public void Dispose()
    {
        foreach (var connection in _connections.Values)
        {
            connection.Dispose();
        }
    }
}
