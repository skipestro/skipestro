using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Forges;
using Skipestro.Master.Tasks;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Catalog;

/// <summary>What came of a change: done, or why not. <see cref="Missing"/> if there is nothing of that name to remove.</summary>
public sealed record CatalogChange(IReadOnlyList<string> Errors, string? InUse = null, bool Missing = false)
{
    public static CatalogChange Done { get; } = new([]);

    public static CatalogChange NotFound { get; } = new([], Missing: true);

    public static CatalogChange Blocked(string reason) => new([], reason);
}

/// <summary>
/// Keeps the catalog in the database and changes it while the master runs. Until it first holds something, a catalog in the
/// settings is taken over at the start; from then on the settings' own is no longer read.
/// </summary>
public sealed class CatalogService(
    SqliteDatabase database,
    TokenProtector protector,
    IEnumerable<IForgeFactory> factories,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<CatalogService> logger) : ICatalog, IDisposable
{
    private static readonly string[] Ended = [SwarmTaskStatus.Done, SwarmTaskStatus.Failed, SwarmTaskStatus.Cancelled];

    private readonly Dictionary<string, IForgeFactory> _factories = factories.ToDictionary(f => f.Type, StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile State? _state;

    /// <summary>The kinds of forge there are adapters for.</summary>
    public IReadOnlyList<string> ForgeTypes { get; } = [.. factories.Select(f => f.Type).Order(StringComparer.Ordinal)];

    public CatalogContent Current => Loaded.Content;

    private State Loaded => _state ?? throw new InvalidOperationException("The catalog is not loaded yet.");

    public Task ChangedAsync(CatalogContent seen, CancellationToken cancellationToken)
    {
        var state = Loaded;
        return ReferenceEquals(state.Content, seen) ? state.Superseded.Task.WaitAsync(cancellationToken) : Task.CompletedTask;
    }

    /// <summary>Reads the catalog, after taking over the settings' one if the database never had any.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var settings = CatalogContent.Of(options.Value);
        var inSettings = settings.Repositories.Count + settings.Workspaces.Count + settings.Forges.Count > 0;
        if (await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM catalog_kept") == 0)
        {
            if (inSettings)
            {
                await ImportAsync(connection, settings, cancellationToken);
            }
        }
        else if (inSettings)
        {
            logger.LogInformation("The catalog is in the database; Repositories, Workspaces and Forges in the settings are no longer read and can be taken out.");
        }

        Publish(await ReadAsync(connection));
    }

    /// <summary>Adds a forge or replaces the one of that name, which keeps its token if none is given and its address stays.</summary>
    public Task<CatalogChange> SaveForgeAsync(string name, ForgeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ChangeAsync(
            async (connection, transaction) =>
            {
                var before = Current.Forges.GetValueOrDefault(name);
                var forge = new ForgeOptions
                {
                    Type = request.Type?.Trim().ToLowerInvariant() ?? "",
                    Url = request.Url?.Trim() ?? "",
                    Token = Given(request.Token) ?? "",
                    AppId = Given(request.AppId),
                    AuthorName = Given(request.AuthorName) ?? before?.AuthorName,
                    AuthorEmail = Given(request.AuthorEmail) ?? before?.AuthorEmail,
                };
                var errors = Named("forge", name);
                if (before is null && forge.AuthorName is null && forge.AuthorEmail is null)
                {
                    errors.Add("A forge needs the name and the e-mail address its commits are to be by.");
                }

                var given = forge.Token.Length > 0;
                if (given && protector.Unavailable is { } unavailable)
                {
                    errors.Add(unavailable);
                }

                // A token must not go to an address it was not given for.
                var stays = before is not null && before.Url == forge.Url && string.Equals(before.Type, forge.Type, StringComparison.OrdinalIgnoreCase);
                if (!given)
                {
                    var (token, appId) = stays && before!.Token.Length > 0 ? (before.Token, before.AppId) : SettingsSignIn(name, forge.Url) ?? ("", null);
                    if (forge.AppId is not null && forge.AppId != appId)
                    {
                        errors.Add("An app signs in with its private key, so give that with its id.");
                    }

                    (forge.Token, forge.AppId) = (token, appId);
                    if (forge.Token.Length == 0)
                    {
                        errors.Add(before is null || stays ? "A forge needs a token." : "With another address the forge needs its token anew.");
                    }
                }

                if (given && _factories.GetValueOrDefault(forge.Type)?.SignInError(forge.Token, forge.AppId) is { } wrong)
                {
                    errors.Add(wrong);
                }

                var content = Current with { Forges = With(Current.Forges, name, forge) };
                errors.AddRange(CatalogRules.Errors(content, ForgeTypes));
                if (errors.Count > 0)
                {
                    return (null, new CatalogChange(errors));
                }

                await WriteForgeAsync(connection, transaction, name, forge, given ? protector.Protect(forge.Token) : null, keepToken: !given && stays);
                return (content, CatalogChange.Done);
            },
            cancellationToken);
    }

    public Task<CatalogChange> RemoveForgeAsync(string name, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                if (!Current.Forges.ContainsKey(name))
                {
                    return (null, CatalogChange.NotFound);
                }

                if (Current.Repositories.Where(r => r.Value.Forge == name).Select(r => r.Key).ToList() is { Count: > 0 } there)
                {
                    return (null, CatalogChange.Blocked($"Repositories are on it: {Listed(there)}."));
                }

                await connection.ExecuteAsync("DELETE FROM forges WHERE name = @name", new { name }, transaction);
                return (Current with { Forges = Without(Current.Forges, name) }, CatalogChange.Done);
            },
            cancellationToken);

    /// <summary>Adds a repository or replaces the one of that name.</summary>
    public Task<CatalogChange> SaveRepositoryAsync(string name, CatalogRepository repository, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                var errors = Named("repository", name);
                if (string.IsNullOrWhiteSpace(repository.Url) || repository.Url.StartsWith('-'))
                {
                    errors.Add("A repository needs the URL workers clone it from.");
                }

                if (BranchNames.Check(repository.BaseBranch) is { Name: null, Reason: var reason })
                {
                    errors.Add($"Base branch: {reason}.");
                }

                var content = Current with { Repositories = With(Current.Repositories, name, repository) };
                errors.AddRange(CatalogRules.Errors(content, ForgeTypes));
                if (errors.Count > 0)
                {
                    return (null, new CatalogChange(errors));
                }

                // Its tasks know their issues and pull requests by numbers, which mean others in another project.
                if (Current.Repositories.GetValueOrDefault(name) is { } before && (before.Forge, before.Project) != (repository.Forge, repository.Project))
                {
                    if (await RepositoryTasksAsync(connection, transaction, name) is { } tasks)
                    {
                        return (null, CatalogChange.Blocked($"It cannot move to another project of a forge: {tasks}"));
                    }

                    await ForgetIssuesAsync(connection, transaction, name);
                }

                await WriteRepositoryAsync(connection, transaction, name, repository);
                return (content, CatalogChange.Done);
            },
            cancellationToken);

    public Task<CatalogChange> RemoveRepositoryAsync(string name, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                if (!Current.Repositories.ContainsKey(name))
                {
                    return (null, CatalogChange.NotFound);
                }

                if (Current.Workspaces.Where(w => w.Value.Root == name || w.Value.Members.ContainsKey(name)).Select(w => w.Key).ToList() is { Count: > 0 } workspaces)
                {
                    return (null, CatalogChange.Blocked($"Workspaces have it: {Listed(workspaces)}."));
                }

                if (await RepositoryTasksAsync(connection, transaction, name) is { } tasks)
                {
                    return (null, CatalogChange.Blocked(tasks));
                }

                await ForgetIssuesAsync(connection, transaction, name);
                await connection.ExecuteAsync("DELETE FROM repositories WHERE name = @name", new { name }, transaction);
                var projects = await InProjectsAsync(connection, transaction, p => p with { Repositories = [.. p.Repositories.Where(r => r != name)] });
                return (Current with { Repositories = Without(Current.Repositories, name), Projects = projects }, CatalogChange.Done);
            },
            cancellationToken);

    /// <summary>Adds a workspace or replaces the one of that name; tasks there are keep the repositories they were made with.</summary>
    public Task<CatalogChange> SaveWorkspaceAsync(string name, CatalogWorkspace workspace, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                var errors = Named("workspace", name);
                var content = Current with { Workspaces = With(Current.Workspaces, name, workspace) };
                errors.AddRange(CatalogRules.Errors(content, ForgeTypes));
                if (errors.Count > 0)
                {
                    return (null, new CatalogChange(errors));
                }

                await WriteWorkspaceAsync(connection, transaction, name, workspace);
                return (content, CatalogChange.Done);
            },
            cancellationToken);

    public Task<CatalogChange> RemoveWorkspaceAsync(string name, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                if (!Current.Workspaces.ContainsKey(name))
                {
                    return (null, CatalogChange.NotFound);
                }

                if (await TasksAsync(connection, transaction, "t.workspace = @name", name) is { } tasks)
                {
                    return (null, CatalogChange.Blocked(tasks));
                }

                await connection.ExecuteAsync("DELETE FROM workspaces WHERE name = @name", new { name }, transaction);
                var projects = await InProjectsAsync(connection, transaction, p => p with { Workspaces = [.. p.Workspaces.Where(w => w != name)] });
                return (Current with { Workspaces = Without(Current.Workspaces, name), Projects = projects }, CatalogChange.Done);
            },
            cancellationToken);

    /// <summary>Adds a project or replaces the one of that name.</summary>
    public Task<CatalogChange> SaveProjectAsync(string name, CatalogProject project, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                List<string> errors = CatalogRules.IsProjectName(name)
                    ? []
                    : [$"'{name}' cannot be the name of a project: at most 60 characters, a letter or digit among them, no slashes."];
                var content = Current with { Projects = With(Current.Projects, name, project) };
                errors.AddRange(CatalogRules.Errors(content, ForgeTypes));
                if (errors.Count > 0)
                {
                    return (null, new CatalogChange(errors));
                }

                await WriteProjectAsync(connection, transaction, name, project);
                return (content, CatalogChange.Done);
            },
            cancellationToken);

    /// <summary>Removes a project; what was in it stays.</summary>
    public Task<CatalogChange> RemoveProjectAsync(string name, CancellationToken cancellationToken) =>
        ChangeAsync(
            async (connection, transaction) =>
            {
                if (!Current.Projects.ContainsKey(name))
                {
                    return (null, CatalogChange.NotFound);
                }

                await connection.ExecuteAsync("DELETE FROM projects WHERE name = @name", new { name }, transaction);
                return (Current with { Projects = Without(Current.Projects, name) }, CatalogChange.Done);
            },
            cancellationToken);

    public void Dispose() => _gate.Dispose();

    /// <summary>Makes one change at a time; it is seen once it is in the database.</summary>
    private async Task<CatalogChange> ChangeAsync(
        Func<IDbConnection, IDbTransaction, Task<(CatalogContent? Content, CatalogChange Change)>> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var (content, result) = await change(connection, transaction);
            if (content is not null)
            {
                await MarkKeptAsync(connection, transaction);
                await transaction.CommitAsync(cancellationToken);
                Publish(content);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Publish(CatalogContent content)
    {
        var before = _state;
        _state = new State(content);
        before?.Superseded.SetResult();
    }

    private async Task ImportAsync(System.Data.Common.DbConnection connection, CatalogContent settings, CancellationToken cancellationToken)
    {
        if (CatalogRules.Errors(settings, ForgeTypes) is { Count: > 0 } errors)
        {
            throw new InvalidOperationException($"The catalog in the settings cannot be taken over: {string.Join(" ", errors)}");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var (name, forge) in settings.Forges)
        {
            var kept = protector.Unavailable is null && !string.IsNullOrWhiteSpace(forge.Token) ? protector.Protect(forge.Token) : null;
            await WriteForgeAsync(connection, transaction, name, forge, kept, keepToken: false);
        }

        foreach (var (name, repository) in settings.Repositories)
        {
            await WriteRepositoryAsync(connection, transaction, name, repository);
        }

        foreach (var (name, workspace) in settings.Workspaces)
        {
            await WriteWorkspaceAsync(connection, transaction, name, workspace);
        }

        await MarkKeptAsync(connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Took the catalog over from the settings, where Repositories, Workspaces and Forges can now be taken out.");
    }

    private async Task<CatalogContent> ReadAsync(IDbConnection connection)
    {
        var forges = new Dictionary<string, ForgeOptions>(StringComparer.Ordinal);
        foreach (var row in await connection.QueryAsync<ForgeRow>("SELECT name AS Name, type AS Type, url AS Url, token AS Token, app_id AS AppId, author_name AS AuthorName, author_email AS AuthorEmail FROM forges ORDER BY name"))
        {
            var (token, appId) = row.Token is not null && protector.Unprotect(row.Token) is { } kept
                ? (kept, row.AppId)
                : SettingsSignIn(row.Name, row.Url) ?? ("", row.AppId);
            if (token.Length == 0)
            {
                logger.LogError("The token of forge {Forge}, or the key of its app, is missing or cannot be read by this account; give it anew.", row.Name);
            }

            if (row.AuthorName is null)
            {
                logger.LogWarning(
                    "Forge {Forge} does not say whom commits are by, so they are by {Author}: 'skipestro forge edit {Name}' sets it.",
                    row.Name,
                    CommitAuthor.Default.Email,
                    row.Name);
            }

            forges[row.Name] = new ForgeOptions { Type = row.Type, Url = row.Url, Token = token, AppId = appId, AuthorName = row.AuthorName, AuthorEmail = row.AuthorEmail };
        }

        var repositories = (await connection.QueryAsync<RepositoryRow>(
            """
            SELECT name AS Name, url AS Url, base_branch AS BaseBranch, branch_template AS BranchTemplate, forge AS Forge, project AS Project, requires AS Requires
            FROM repositories ORDER BY name
            """)).ToDictionary(
                r => r.Name,
                r => new CatalogRepository { Url = r.Url, BaseBranch = r.BaseBranch, BranchTemplate = r.BranchTemplate, Forge = r.Forge, Project = r.Project, Requires = Parse<List<string>>(r.Requires) },
                StringComparer.Ordinal);
        var workspaces = (await connection.QueryAsync<WorkspaceRow>("SELECT name AS Name, root AS Root, members AS Members, requires AS Requires FROM workspaces ORDER BY name"))
            .ToDictionary(
                w => w.Name,
                w => new CatalogWorkspace { Root = w.Root, Members = Parse<Dictionary<string, string>>(w.Members), Requires = Parse<List<string>>(w.Requires) },
                StringComparer.Ordinal);
        var projects = (await connection.QueryAsync<ProjectRow>("SELECT name AS Name, repositories AS Repositories, workspaces AS Workspaces FROM projects ORDER BY name"))
            .ToDictionary(p => p.Name, p => new CatalogProject(Parse<List<string>>(p.Repositories), Parse<List<string>>(p.Workspaces)), StringComparer.Ordinal);
        return new CatalogContent(repositories, workspaces, forges) { Projects = projects };
    }

    /// <summary>The settings' token and its app, which stand in where none can be kept but go only to the address they stand beside.</summary>
    private (string Token, string? AppId)? SettingsSignIn(string name, string url) =>
        options.Value.Forges.GetValueOrDefault(name) is { } forge && forge.Url == url && !string.IsNullOrWhiteSpace(forge.Token) ? (forge.Token, Given(forge.AppId)) : null;

    /// <summary>What unfinished tasks need the repository, or null if none do.</summary>
    private static Task<string?> RepositoryTasksAsync(IDbConnection connection, IDbTransaction transaction, string name) =>
        TasksAsync(
            connection,
            transaction,
            "(t.repository = @name OR t.issue_repository = @name OR EXISTS (SELECT 1 FROM task_repositories r WHERE r.task_id = t.id AND r.repository = @name))",
            name);

    // The draft of an issue only mirrors it: it goes with the issue's repository, and follows what its labels name.
    private static async Task<string?> TasksAsync(IDbConnection connection, IDbTransaction transaction, string which, string name)
    {
        var titles = (await connection.QueryAsync<string>(
            $"SELECT t.title FROM tasks t WHERE t.status NOT IN @ended AND NOT (t.status = @draft AND t.issue_number IS NOT NULL) AND {which} ORDER BY t.created_at",
            new { name, ended = Ended, draft = SwarmTaskStatus.Draft },
            transaction)).ToList();
        return titles.Count == 0 ? null : $"Tasks that have not ended need it: {Listed(titles)}.";
    }

    /// <summary>Drops the drafts of the repository's issues, and which of those are not to be taken again.</summary>
    private static Task<int> ForgetIssuesAsync(IDbConnection connection, IDbTransaction transaction, string repository) =>
        connection.ExecuteAsync(
            """
            DELETE FROM tasks WHERE issue_repository = @repository AND issue_number IS NOT NULL AND status = @draft;
            DELETE FROM dismissed_issues WHERE repository = @repository;
            """,
            new { repository, draft = SwarmTaskStatus.Draft },
            transaction);

    private static Task<int> WriteForgeAsync(IDbConnection connection, IDbTransaction transaction, string name, ForgeOptions forge, byte[]? token, bool keepToken) =>
        connection.ExecuteAsync(
            """
            INSERT INTO forges (name, type, url, token, app_id, author_name, author_email) VALUES (@name, @Type, @Url, @token, @appId, @authorName, @authorEmail)
            ON CONFLICT (name) DO UPDATE SET
                type = excluded.type, url = excluded.url, author_name = excluded.author_name, author_email = excluded.author_email,
                token = CASE WHEN @keepToken THEN token ELSE excluded.token END,
                app_id = CASE WHEN @keepToken THEN app_id ELSE excluded.app_id END
            """,
            new { name, forge.Type, forge.Url, token, keepToken, appId = Given(forge.AppId), authorName = Given(forge.AuthorName), authorEmail = Given(forge.AuthorEmail) },
            transaction);

    private static Task<int> WriteRepositoryAsync(IDbConnection connection, IDbTransaction transaction, string name, CatalogRepository repository) =>
        connection.ExecuteAsync(
            """
            INSERT INTO repositories (name, url, base_branch, branch_template, forge, project, requires)
            VALUES (@name, @Url, @BaseBranch, @BranchTemplate, @Forge, @Project, @requires)
            ON CONFLICT (name) DO UPDATE SET
                url = excluded.url, base_branch = excluded.base_branch, branch_template = excluded.branch_template,
                forge = excluded.forge, project = excluded.project, requires = excluded.requires
            """,
            new
            {
                name,
                repository.Url,
                repository.BaseBranch,
                repository.BranchTemplate,
                repository.Forge,
                repository.Project,
                requires = JsonSerializer.Serialize(repository.Requires),
            },
            transaction);

    private static Task<int> WriteWorkspaceAsync(IDbConnection connection, IDbTransaction transaction, string name, CatalogWorkspace workspace) =>
        connection.ExecuteAsync(
            """
            INSERT INTO workspaces (name, root, members, requires) VALUES (@name, @Root, @members, @requires)
            ON CONFLICT (name) DO UPDATE SET root = excluded.root, members = excluded.members, requires = excluded.requires
            """,
            new { name, workspace.Root, members = JsonSerializer.Serialize(workspace.Members), requires = JsonSerializer.Serialize(workspace.Requires) },
            transaction);

    private static Task<int> WriteProjectAsync(IDbConnection connection, IDbTransaction transaction, string name, CatalogProject project) =>
        connection.ExecuteAsync(
            """
            INSERT INTO projects (name, repositories, workspaces) VALUES (@name, @repositories, @workspaces)
            ON CONFLICT (name) DO UPDATE SET repositories = excluded.repositories, workspaces = excluded.workspaces
            """,
            new { name, repositories = JsonSerializer.Serialize(project.Repositories), workspaces = JsonSerializer.Serialize(project.Workspaces) },
            transaction);

    /// <summary>Takes something out of all projects: grouping what there is keeps nothing from being removed.</summary>
    private async Task<IReadOnlyDictionary<string, CatalogProject>> InProjectsAsync(
        IDbConnection connection, IDbTransaction transaction, Func<CatalogProject, CatalogProject> without)
    {
        var projects = Current.Projects.ToDictionary(p => p.Key, p => without(p.Value), StringComparer.Ordinal);
        foreach (var (name, project) in projects)
        {
            await WriteProjectAsync(connection, transaction, name, project);
        }

        return projects;
    }

    private Task<int> MarkKeptAsync(IDbConnection connection, IDbTransaction transaction) =>
        connection.ExecuteAsync(
            "INSERT INTO catalog_kept (since) SELECT @now WHERE NOT EXISTS (SELECT 1 FROM catalog_kept)",
            new { now = timeProvider.GetUtcNow().ToString("O") },
            transaction);

    private static List<string> Named(string kind, string name) =>
        CatalogRules.IsName(name) ? [] : [$"'{name}' cannot be the name of a {kind}: letters, digits, '.', '_' and '-' only."];

    private static Dictionary<string, T> With<T>(IReadOnlyDictionary<string, T> entries, string name, T entry) =>
        new(entries, StringComparer.Ordinal) { [name] = entry };

    private static Dictionary<string, T> Without<T>(IReadOnlyDictionary<string, T> entries, string name) =>
        entries.Where(e => e.Key != name).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    private static string? Given(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Listed(List<string> names) =>
        string.Join(", ", names.Take(5).Select(n => $"'{n}'")) + (names.Count > 5 ? $" and {names.Count - 5} more" : "");

    private static T Parse<T>(string json)
        where T : new() => JsonSerializer.Deserialize<T>(json) ?? new T();

    private sealed class State(CatalogContent content)
    {
        public CatalogContent Content { get; } = content;

        public TaskCompletionSource Superseded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ForgeRow
    {
        public string Name { get; init; } = "";
        public string Type { get; init; } = "";
        public string Url { get; init; } = "";
        public byte[]? Token { get; init; }
        public string? AppId { get; init; }
        public string? AuthorName { get; init; }
        public string? AuthorEmail { get; init; }
    }

    private sealed class RepositoryRow
    {
        public string Name { get; init; } = "";
        public string Url { get; init; } = "";
        public string BaseBranch { get; init; } = "";
        public string? BranchTemplate { get; init; }
        public string? Forge { get; init; }
        public string? Project { get; init; }
        public string Requires { get; init; } = "[]";
    }

    private sealed class ProjectRow
    {
        public string Name { get; init; } = "";
        public string Repositories { get; init; } = "[]";
        public string Workspaces { get; init; } = "[]";
    }

    private sealed class WorkspaceRow
    {
        public string Name { get; init; } = "";
        public string Root { get; init; } = "";
        public string Members { get; init; } = "{}";
        public string Requires { get; init; } = "[]";
    }
}

/// <summary>Loads the catalog before anything of the master that reads it starts.</summary>
public sealed class CatalogLoader(CatalogService catalog) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => catalog.LoadAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
