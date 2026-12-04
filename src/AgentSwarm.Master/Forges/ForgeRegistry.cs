using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>A catalog repository that lives on a forge, with the adapters to reach it.</summary>
public sealed record ForgeRepository(string Name, CatalogRepository Catalog, string Project, ITaskSource Issues, IForge Forge);

/// <summary>Hands out the task source and forge adapters of the catalog's repositories.</summary>
public interface IForgeRegistry
{
    /// <summary>The catalog repositories that live on a forge.</summary>
    IReadOnlyList<ForgeRepository> Repositories { get; }

    /// <summary>The repository by catalog name, or null if it is not on a forge.</summary>
    ForgeRepository? Find(string name);
}

/// <summary>Builds one adapter per configured forge.</summary>
public sealed class ForgeRegistry : IForgeRegistry, IDisposable
{
    private readonly List<IDisposable> _adapters = [];
    private readonly Dictionary<string, ForgeRepository> _repositories = new(StringComparer.Ordinal);

    public ForgeRegistry(IOptions<MasterOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var adapters = new Dictionary<string, ForgejoAdapter>(StringComparer.Ordinal);
        foreach (var (name, forge) in options.Value.Forges)
        {
            if (!string.Equals(forge.Type, "forgejo", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Forge '{name}' is of type '{forge.Type}'; only 'forgejo' is supported.");
            }

            var url = forge.Url.EndsWith('/') ? forge.Url : forge.Url + "/";
            var adapter = new ForgejoAdapter(new Uri(url), forge.Token);
            adapters[name] = adapter;
            _adapters.Add(adapter);
        }

        foreach (var (name, repository) in options.Value.Repositories)
        {
            if (string.IsNullOrEmpty(repository.Forge))
            {
                continue;
            }

            if (!adapters.TryGetValue(repository.Forge, out var adapter))
            {
                throw new InvalidOperationException($"Repository '{name}' refers to forge '{repository.Forge}', which is not configured.");
            }

            if (string.IsNullOrEmpty(repository.Project))
            {
                throw new InvalidOperationException($"Repository '{name}' is on forge '{repository.Forge}' but names no project.");
            }

            _repositories[name] = new ForgeRepository(name, repository, repository.Project, adapter, adapter);
        }
    }

    public IReadOnlyList<ForgeRepository> Repositories => [.. _repositories.Values];

    public ForgeRepository? Find(string name) => _repositories.GetValueOrDefault(name);

    public void Dispose()
    {
        foreach (var adapter in _adapters)
        {
            adapter.Dispose();
        }
    }
}
