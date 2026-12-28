using System.Text.RegularExpressions;
using Skipestro.Forges;
using Skipestro.Master.Forges;

namespace Skipestro.Master.Catalog;

/// <summary>
/// What a repository new to the catalog could be there. <paramref name="Url"/> is the address asked about, <paramref name="ForgeUrl"/> the one
/// its forge gives for workers; <paramref name="Problem"/> says why the forge knows nothing of it. What nobody knows is null.
/// </summary>
public sealed record RepositorySuggestion(string Name, string Url, string? BaseBranch = null, string? Forge = null, string? Project = null, string? ForgeUrl = null, string? Problem = null);

/// <summary>The catalog's name for what an address leads to, or if it has none, what to add it as.</summary>
public sealed record RepositoryFound(string? Name, RepositorySuggestion? Suggestion = null);

/// <summary>Finds what repository a local clone is of, by the address it has.</summary>
public sealed partial class RepositoryLookup(ICatalog catalog, IForgeRegistry forges)
{
    public async Task<RepositoryFound> FindAsync(string url, CancellationToken cancellationToken)
    {
        var now = catalog.Current;
        url = GitAddress.WithoutSecrets(url);
        var address = GitAddress.Of(url);
        if (now.Repositories.OrderBy(r => r.Key, StringComparer.Ordinal).FirstOrDefault(r => Is(now, r.Value, url, address)) is { Key: { } known })
        {
            return new RepositoryFound(known);
        }

        RepositorySuggestion? unanswered = null;
        foreach (var (name, forge) in now.Forges.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (address is null || ProjectOn(forge, address) is not { } path)
            {
                continue;
            }

            string problem;
            try
            {
                var projects = forges.FindForge(name) is { } connected ? await connected.GetProjectsAsync(cancellationToken) : [];
                if (projects.FirstOrDefault(p => string.Equals(p.Project, path, StringComparison.OrdinalIgnoreCase)) is { } project)
                {
                    return new RepositoryFound(null, new RepositorySuggestion(NameFor(now, project.Project), url, project.DefaultBranch, name, project.Project, project.Url));
                }

                problem = $"The master's user cannot write to '{path}' on {name}, or there is no such repository.";
            }
            catch (ForgeException ex)
            {
                problem = ex.Message;
            }

            // Another forge may be on the same host.
            unanswered ??= new RepositorySuggestion(NameFor(now, path), url, Forge: name, Project: path, Problem: problem);
        }

        return new RepositoryFound(null, unanswered ?? new RepositorySuggestion(NameFor(now, address?.Path ?? url), url));
    }

    private static bool Is(CatalogContent catalog, CatalogRepository repository, string url, GitAddress? address)
    {
        if (address is null)
        {
            return repository.Url == url;
        }

        // A forge tells its web address, so that an SSH address need not be taken for any server at the same host.
        var forge = catalog.Forges.GetValueOrDefault(repository.Forge ?? "");
        return (GitAddress.Of(repository.Url) is { } own && own.IsSameAs(address) && (forge is null || own.Web == address.Web))
            || (forge is not null && repository.Project is { } project && string.Equals(ProjectOn(forge, address), project, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The path on a forge an address leads to, or null if it leads elsewhere. A forge under a path of its host has that in its web addresses alone.</summary>
    private static string? ProjectOn(ForgeOptions forge, GitAddress address)
    {
        if (GitAddress.Of(forge.Url) is not { } site || !site.IsOnServerOf(address))
        {
            return null;
        }

        return !address.Web || site.Path.Length == 0 ? address.Path
            : address.Path.StartsWith($"{site.Path}/", StringComparison.OrdinalIgnoreCase) ? address.Path[(site.Path.Length + 1)..] : null;
    }

    /// <summary>The repository's own name, or if that is taken one with its owner's, and then with a number.</summary>
    private static string NameFor(CatalogContent catalog, string path)
    {
        var parts = path.Split('/', '\\').Select(p => Unfit().Replace(p, "-").Trim('-', '.')).Where(p => p.Length > 0).ToArray();
        var own = parts.Length == 0 ? "repository" : parts[^1];
        var owned = parts.Length > 1 ? $"{parts[^2]}-{own}" : own;
        return new[] { own, owned }.Concat(Enumerable.Range(2, catalog.Repositories.Count + 1).Select(n => $"{owned}-{n}"))
            .First(n => !catalog.Repositories.ContainsKey(n));
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex Unfit();
}
