namespace AgentSwarm.Cli.Catalog;

/// <summary>A forge as the master tells of it.</summary>
internal sealed record ForgeInfo(string Type, string Url, bool HasToken, string? AuthorName = null, string? AuthorEmail = null, string? AppId = null);

/// <summary>An app of a forge the master is to sign in as; the one it is already where <paramref name="Id"/> is null.</summary>
internal sealed record AppSignIn(string? Id, string Key);

internal sealed record RepositoryInfo(
    string Url, string BaseBranch, string? BranchTemplate = null, string? Forge = null, string? Project = null, IReadOnlyList<string>? Requires = null);

internal sealed record WorkspaceInfo(string Root, IReadOnlyDictionary<string, string> Members, IReadOnlyList<string>? Requires = null);

internal sealed record CatalogInfo(
    IReadOnlyDictionary<string, RepositoryInfo> Repositories,
    IReadOnlyDictionary<string, WorkspaceInfo> Workspaces,
    IReadOnlyDictionary<string, ForgeInfo> Forges,
    IReadOnlyList<string> ForgeTypes);

/// <summary>A repository on a forge that the master's user there can write to.</summary>
internal sealed record ProjectInfo(string Project, string Url, string DefaultBranch);

/// <summary>What the master's catalog can be asked for and told. What the master refuses is a <see cref="CliException"/> with its reason.</summary>
internal interface ICatalogMaster
{
    Task<CatalogInfo> GetCatalogAsync(CancellationToken cancellationToken);

    /// <summary>The repositories the master can work with on one of its forges.</summary>
    Task<IReadOnlyList<ProjectInfo>> GetProjectsAsync(string forge, CancellationToken cancellationToken);

    /// <summary>Adds or replaces a forge; without a token, or the name or address its commits are by, it keeps what it has. With the id of an app the token is its private key.</summary>
    Task SaveForgeAsync(string name, string type, string url, string? token, string? appId, string? authorName, string? authorEmail, CancellationToken cancellationToken);

    Task SaveRepositoryAsync(string name, RepositoryInfo repository, CancellationToken cancellationToken);

    Task SaveWorkspaceAsync(string name, WorkspaceInfo workspace, CancellationToken cancellationToken);

    Task RemoveForgeAsync(string name, CancellationToken cancellationToken);

    Task RemoveRepositoryAsync(string name, CancellationToken cancellationToken);

    Task RemoveWorkspaceAsync(string name, CancellationToken cancellationToken);
}
