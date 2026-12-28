using Skipestro.Forges;
using Skipestro.Master.Forges;

namespace Skipestro.Master.Catalog;

/// <summary>
/// A forge as asked for; without a token the one there is stays, unless the address changes, and so do the name and the address its
/// commits are by. A new forge needs them all. With the id of an app the token is the app's private key, without it that of a user.
/// </summary>
public sealed record ForgeRequest(string? Type, string? Url, string? Token = null, string? AuthorName = null, string? AuthorEmail = null, string? AppId = null);

/// <summary>A repository as asked for, whole: what is left out is empty.</summary>
public sealed record RepositoryRequest(
    string? Url, string? BaseBranch = null, string? BranchTemplate = null, string? Forge = null, string? Project = null, IReadOnlyList<string>? Requires = null);

/// <summary>A workspace as asked for, whole.</summary>
public sealed record WorkspaceRequest(string? Root, IReadOnlyDictionary<string, string>? Members = null, IReadOnlyList<string>? Requires = null);

/// <summary>A project as asked for, whole: names of the catalog's repositories and workspaces.</summary>
public sealed record ProjectRequest(IReadOnlyList<string>? Repositories = null, IReadOnlyList<string>? Workspaces = null);

/// <summary>A forge as told: whether there is a token, never which.</summary>
public sealed record ForgeView(string Type, string Url, bool HasToken, string? AuthorName, string? AuthorEmail, string? AppId = null);

public sealed record CatalogView(
    IReadOnlyDictionary<string, CatalogRepository> Repositories,
    IReadOnlyDictionary<string, CatalogWorkspace> Workspaces,
    IReadOnlyDictionary<string, ForgeView> Forges,
    IReadOnlyList<string> ForgeTypes,
    IReadOnlyDictionary<string, CatalogProject> Projects);

/// <summary>Whether the forge of a repository gives the master a token for git on the workers, or why it refuses; never which.</summary>
public sealed record GitTokenView(bool Given, string? Error = null);

/// <summary>Shows the catalog and changes it.</summary>
internal static class CatalogApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/catalog", (CatalogService catalog) => View(catalog));

        // What repository a clone at a person's is of; the address is all that tells.
        app.MapGet("/catalog/repository", async (string? url, RepositoryLookup lookup, CancellationToken ct) =>
            Given(url) is { } given ? Results.Ok(await lookup.FindAsync(given, ct)) : Results.BadRequest(new { error = "Give the address as url." }));

        app.MapGet("/repositories", (ICatalog catalog) => catalog.Current.Repositories.Keys.Order(StringComparer.Ordinal));
        app.MapPut("/repositories/{name}", async (string name, RepositoryRequest request, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.SaveRepositoryAsync(
                name,
                new CatalogRepository
                {
                    Url = request.Url?.Trim() ?? "",
                    BaseBranch = Given(request.BaseBranch) ?? "main",
                    BranchTemplate = Given(request.BranchTemplate),
                    Forge = Given(request.Forge),
                    Project = Given(request.Project),
                    Requires = [.. request.Requires ?? []],
                },
                ct)));
        app.MapDelete("/repositories/{name}", async (string name, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.RemoveRepositoryAsync(name, ct)));

        // A token is made for the answer and forgotten: whether the forge does it shows in no other way.
        app.MapGet("/repositories/{name}/git-token", async (string name, ICatalog catalog, IForgeRegistry forges, CancellationToken ct) =>
        {
            if (!catalog.Current.Repositories.ContainsKey(name))
            {
                return Answer(CatalogChange.NotFound);
            }

            try
            {
                return Results.Ok(new GitTokenView(forges.Find(name) is { } repository && await repository.Forge.SignInToGitAsync(repository.Project, ct) is not null));
            }
            catch (ForgeException ex)
            {
                return Results.Ok(new GitTokenView(false, ex.Message));
            }
        });

        app.MapGet("/workspaces", (ICatalog catalog) => catalog.Current.Workspaces.Keys.Order(StringComparer.Ordinal));
        app.MapPut("/workspaces/{name}", async (string name, WorkspaceRequest request, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.SaveWorkspaceAsync(
                name,
                new CatalogWorkspace
                {
                    Root = request.Root?.Trim() ?? "",
                    Members = (request.Members ?? new Dictionary<string, string>()).ToDictionary(m => m.Key, m => m.Value ?? "", StringComparer.Ordinal),
                    Requires = [.. request.Requires ?? []],
                },
                ct)));
        app.MapDelete("/workspaces/{name}", async (string name, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.RemoveWorkspaceAsync(name, ct)));

        app.MapPut("/projects/{name}", async (string name, ProjectRequest request, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.SaveProjectAsync(name, new CatalogProject(Each(request.Repositories), Each(request.Workspaces)), ct)));
        app.MapDelete("/projects/{name}", async (string name, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.RemoveProjectAsync(name, ct)));

        app.MapPut("/forges/{name}", async (string name, ForgeRequest request, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.SaveForgeAsync(name, request, ct)));
        app.MapDelete("/forges/{name}", async (string name, CatalogService catalog, CancellationToken ct) =>
            Answer(await catalog.RemoveForgeAsync(name, ct)));

        // What the catalog could take from a forge; also tells whether the forge takes the token.
        app.MapGet("/forges/{name}/projects", async (string name, IForgeRegistry forges, CancellationToken ct) =>
        {
            if (forges.FindForge(name) is not { } forge)
            {
                return Answer(CatalogChange.NotFound);
            }

            try
            {
                return Results.Ok(await forge.GetProjectsAsync(ct));
            }
            catch (ForgeException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }

    private static CatalogView View(CatalogService catalog)
    {
        var now = catalog.Current;
        return new CatalogView(
            now.Repositories,
            now.Workspaces,
            now.Forges.ToDictionary(f => f.Key, f => new ForgeView(f.Value.Type, f.Value.Url, f.Value.Token.Length > 0, f.Value.AuthorName, f.Value.AuthorEmail, f.Value.AppId), StringComparer.Ordinal),
            catalog.ForgeTypes,
            now.Projects);
    }

    private static IResult Answer(CatalogChange change) => change switch
    {
        { Missing: true } => Results.NotFound(new { error = "The catalog has nothing by that name." }),
        { InUse: { } reason } => Results.Conflict(new { error = reason }),
        { Errors.Count: > 0 } => Results.BadRequest(new { error = string.Join(" ", change.Errors) }),
        _ => Results.NoContent(),
    };

    private static List<string> Each(IReadOnlyList<string>? names) => [.. (names ?? []).Distinct(StringComparer.Ordinal)];

    private static string? Given(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
