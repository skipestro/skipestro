using Skipestro.Contracts;

namespace Skipestro.Master.Catalog;

/// <summary>
/// The repositories tasks are put on, the workspaces made of them and the forges they live on, as they are at one moment.
/// A change makes a new one, in which an entry that was not touched stays the same object.
/// </summary>
public sealed record CatalogContent(
    IReadOnlyDictionary<string, CatalogRepository> Repositories,
    IReadOnlyDictionary<string, CatalogWorkspace> Workspaces,
    IReadOnlyDictionary<string, ForgeOptions> Forges)
{
    /// <summary>What a person groups their work by. Tasks and workers know nothing of it, and the settings never held any.</summary>
    public IReadOnlyDictionary<string, CatalogProject> Projects { get; init; } = new Dictionary<string, CatalogProject>();

    public static CatalogContent Empty { get; } = Of(new MasterOptions());

    /// <summary>The catalog the settings hold.</summary>
    public static CatalogContent Of(MasterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new CatalogContent(options.Repositories, options.Workspaces, options.Forges);
    }

    /// <summary>Whom the agent's commits in a repository are by, as its forge has it; null if it is on none or the forge names nobody.</summary>
    internal CommitAuthor? AuthorIn(CatalogRepository repository) =>
        !string.IsNullOrEmpty(repository.Forge) && Forges.GetValueOrDefault(repository.Forge) is { AuthorName: { Length: > 0 } name, AuthorEmail: { Length: > 0 } email }
            ? new CommitAuthor(name, email)
            : null;

    /// <summary>The components a task needs: what its workspace, if any, each of its repositories and the task itself require, each once.</summary>
    internal IReadOnlyList<string> RequiredComponents(string? workspace, IEnumerable<string> repositories, IEnumerable<string>? own = null) =>
        (workspace is null ? [] : Workspaces.GetValueOrDefault(workspace)?.Requires ?? [])
            .Concat(repositories.SelectMany(name => Repositories.GetValueOrDefault(name)?.Requires ?? []))
            .Concat(own ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
}

/// <summary>Repositories and workspaces of the catalog, by name, that a person sees together. Each may be in several projects or in none.</summary>
public sealed record CatalogProject(IReadOnlyList<string> Repositories, IReadOnlyList<string> Workspaces);

/// <summary>The catalog as it is now, for those who read it.</summary>
public interface ICatalog
{
    CatalogContent Current { get; }

    /// <summary>Waits until the catalog is no longer <paramref name="seen"/>; returns at once if it is not even now.</summary>
    Task ChangedAsync(CatalogContent seen, CancellationToken cancellationToken);
}
