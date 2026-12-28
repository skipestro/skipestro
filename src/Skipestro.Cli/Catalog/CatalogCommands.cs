namespace Skipestro.Cli.Catalog;

/// <summary>What of a repository was given on the command line; an empty text clears what can be empty.</summary>
internal sealed record RepositoryOptions(
    string? Url = null, string? BaseBranch = null, string? BranchTemplate = null, string? Forge = null, string? Project = null, IReadOnlyList<string>? Requires = null)
{
    public bool Any => Url is not null || BaseBranch is not null || BranchTemplate is not null || Forge is not null || Project is not null || Requires is { Count: > 0 };
}

/// <summary>What of a workspace was given on the command line, its members as <c>name=folder</c> or a name alone.</summary>
internal sealed record WorkspaceOptions(string? Root = null, IReadOnlyList<string>? Members = null, IReadOnlyList<string>? Requires = null)
{
    public bool Any => Root is not null || Members is { Count: > 0 } || Requires is { Count: > 0 };
}

/// <summary>Shows and changes the master's catalog: its forges, repositories, workspaces and projects. What is not given is asked for.</summary>
internal sealed class CatalogCommands(ITerminal terminal, ICatalogMaster master, RepositoryReach reach)
{
    private const string Clear = "-";
    private const string AuthorName = "Name the agents' commits are to be by";
    private const string AuthorEmail = "E-mail address they are to be by, which should be one of that account's for the forge to show them as its own";

    public async Task ListForgesAsync(CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        List<string[]> rows = [["FORGE", "TYPE", "STATE", "COMMITS BY", "ADDRESS"]];
        rows.AddRange(catalog.Forges.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new[]
        {
            f.Key,
            f.Value.Type,
            (f.Value.HasToken, f.Value.AppId) switch
            {
                (true, null) => "configured",
                (true, var app) => $"configured, app {app}",
                (false, null) => "needs its token",
                (false, _) => "needs its app's key",
            },
            f.Value.AuthorName is null ? "not set" : $"{f.Value.AuthorName} <{f.Value.AuthorEmail}>",
            f.Value.Url,
        }));
        rows.AddRange(catalog.ForgeTypes
            .Where(t => !catalog.Forges.Values.Any(f => string.Equals(f.Type, t, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new[] { "-", t, "not configured", "", "" }));
        Table(rows);
    }

    public async Task AddForgeAsync(
        string name, string? type, string? url, string? token, AppSignIn? app, string? authorName, string? authorEmail, CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        Absent(catalog.Forges, name, "forge");
        if (app is { Id: null })
        {
            throw new CliException("Name the app the key is of with --app-id.");
        }

        type ??= One(
            "Kind of forge",
            [.. catalog.ForgeTypes.Select(t => new Choice(t))],
            "Name the kind of forge with --type.");
        url ??= Required("Its web address:", "Give its address with --url.");
        token ??= app?.Key ?? Token("API token of the master's user there:", "Give the token's file with --token-file, or an app with --app-id and --app-key-file.");
        authorName ??= Required($"{AuthorName}:", "Give the name commits are to be by with --author-name.");
        authorEmail ??= Required($"{AuthorEmail}:", "Give the e-mail address commits are to be by with --author-email.");
        await master.SaveForgeAsync(name, type, url, token, app?.Id, authorName, authorEmail, cancellationToken);
        await TellForgeAsync(name, cancellationToken);
    }

    public async Task EditForgeAsync(
        string name, string? url, string? token, AppSignIn? app, string? authorName, string? authorEmail, CancellationToken cancellationToken)
    {
        var forge = Present((await master.GetCatalogAsync(cancellationToken)).Forges, name, "forge");
        if (url is null && token is null && app is null && authorName is null && authorEmail is null)
        {
            Someone("Give what to change with --url, --token-file, --app-id and --app-key-file, --author-name or --author-email.");
            url = Ask("Its web address", forge.Url);

            // A key has many lines, which nobody types.
            token = forge.AppId is not null ? null : terminal.AskSecret(url == forge.Url && forge.HasToken ? "Another API token, Enter to keep the one there is:" : "API token of the master's user there:");
            authorName = forge.AuthorName is null ? terminal.Ask($"{AuthorName}:") : Ask(AuthorName, forge.AuthorName);
            authorEmail = forge.AuthorEmail is null ? terminal.Ask($"{AuthorEmail}:") : Ask(AuthorEmail, forge.AuthorEmail);
        }
        else if (url is not null && url != forge.Url && token is null && app is null && forge.AppId is null)
        {
            token = Token("Its token, anew for the other address:", "Another address needs the token anew: give its file with --token-file.");
        }

        if (forge.AppId is not null && url is not null && url != forge.Url && token is null && app is null)
        {
            throw new CliException("Another address needs the app's key anew: give its file with --app-key-file, along with --url.");
        }

        var appId = app is null ? null : app.Id ?? forge.AppId ?? throw new CliException("Name the app the key is of with --app-id.");
        token = app?.Key ?? token;
        await master.SaveForgeAsync(name, forge.Type, url ?? forge.Url, string.IsNullOrEmpty(token) ? null : token, appId, Given(authorName), Given(authorEmail), cancellationToken);
        await TellForgeAsync(name, cancellationToken);
    }

    public Task RemoveForgeAsync(string name, bool yes, CancellationToken cancellationToken) =>
        RemoveAsync($"the forge '{name}' and its token", yes, () => master.RemoveForgeAsync(name, cancellationToken));

    public async Task ListRepositoriesAsync(CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        if (catalog.Repositories.Count == 0)
        {
            terminal.Write("There are no repositories.");
            return;
        }

        List<string[]> rows = [["REPOSITORY", "BASE BRANCH", "ON THE FORGE", "NEEDS", "URL"]];
        rows.AddRange(catalog.Repositories.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new[]
        {
            r.Key, r.Value.BaseBranch, r.Value.Forge is null ? "-" : $"{r.Value.Forge}: {r.Value.Project}", Listed(r.Value.Requires), r.Value.Url,
        }));
        Table(rows);
    }

    /// <summary>Adds the repository given, or those chosen from what a forge has.</summary>
    public async Task AddRepositoryAsync(string? name, RepositoryOptions options, bool check, CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        if (name is not null)
        {
            Absent(catalog.Repositories, name, "repository");
        }

        var added = new List<(string Name, RepositoryInfo Repository)>();
        if (options.Project is null && (options.Url is not null || (options.Forge is null && catalog.Forges.Count == 0)))
        {
            if (options.Forge is not null)
            {
                throw new CliException("A repository on a forge needs its project there: --project team/app.");
            }

            var url = options.Url ?? Required("The URL workers clone it from:", "Give the URL with --url.");
            added.Add((name ?? NameOf(url), Made(options, url, "main", null, null)));
        }
        else
        {
            var forge = options.Forge ?? One(
                "On which forge",
                [.. catalog.Forges.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new Choice(f.Key, f.Value.Url))],
                catalog.Forges.Count == 0 ? "No forge is configured: 'skipestro forge add' does that." : "Name the forge with --forge.");
            Present(catalog.Forges, forge, "forge");
            foreach (var project in await ProjectsAsync(catalog, forge, name, options, cancellationToken))
            {
                added.Add((name ?? NameOf(project.Project), Made(options, project.Url, project.DefaultBranch, forge, project.Project)));
            }
        }

        foreach (var (repositoryName, repository) in added)
        {
            var free = repositoryName;
            while (catalog.Repositories.ContainsKey(free) || added.Count(a => a.Name == free) > 1)
            {
                free = Required($"There is a repository '{free}' already. A name for {repository.Project ?? repository.Url}:", $"There is a repository '{free}' already: give another name.");
            }

            await master.SaveRepositoryAsync(free, repository, cancellationToken);
            terminal.Write($"Added the repository '{free}'.");
            if (check)
            {
                await CheckAsync(free, repository, cancellationToken);
            }
        }
    }

    public async Task EditRepositoryAsync(string name, RepositoryOptions options, bool check, CancellationToken cancellationToken)
    {
        var before = Present((await master.GetCatalogAsync(cancellationToken)).Repositories, name, "repository");
        if (!options.Any)
        {
            Someone("Give what to change, such as --base or --require.");
            options = new RepositoryOptions(
                Ask("The URL workers clone it from", before.Url),
                Ask("Base branch", before.BaseBranch),
                AskOptional("Template of its task branches", before.BranchTemplate),
                Requires: AskList("Components its tasks need", before.Requires));
        }

        var forge = options.Forge ?? before.Forge;
        var after = new RepositoryInfo(
            options.Url ?? before.Url,
            options.BaseBranch ?? before.BaseBranch,
            Given(options.BranchTemplate ?? before.BranchTemplate),
            Given(forge),
            string.IsNullOrEmpty(forge) ? null : options.Project ?? before.Project,
            Required(options.Requires, before.Requires));
        await master.SaveRepositoryAsync(name, after, cancellationToken);
        terminal.Write($"Changed the repository '{name}'.");
        if (check && (after.Url, after.BaseBranch) != (before.Url, before.BaseBranch))
        {
            await CheckAsync(name, after, cancellationToken);
        }
    }

    /// <summary>Has every worker's machine try whether it gets at the repository.</summary>
    public async Task CheckRepositoryAsync(string name, CancellationToken cancellationToken) =>
        await CheckAsync(name, Present((await master.GetCatalogAsync(cancellationToken)).Repositories, name, "repository"), cancellationToken);

    public Task RemoveRepositoryAsync(string name, bool yes, CancellationToken cancellationToken) =>
        RemoveAsync($"the repository '{name}' from the catalog; the repository itself stays", yes, () => master.RemoveRepositoryAsync(name, cancellationToken));

    public async Task ListWorkspacesAsync(CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        if (catalog.Workspaces.Count == 0)
        {
            terminal.Write("There are no workspaces.");
            return;
        }

        List<string[]> rows = [["WORKSPACE", "ROOT", "NEEDS", "MEMBERS"]];
        rows.AddRange(catalog.Workspaces.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => new[]
        {
            w.Key, w.Value.Root, Listed(w.Value.Requires), Listed([.. w.Value.Members.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Key == m.Value ? m.Key : $"{m.Key}={m.Value}")]),
        }));
        Table(rows);
    }

    public async Task AddWorkspaceAsync(string name, WorkspaceOptions options, CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        Absent(catalog.Workspaces, name, "workspace");
        var workspace = options.Root is null
            ? ChooseWorkspace(catalog, null, options, "Name the root repository with --root.")
            : new WorkspaceInfo(options.Root, Members(options.Members), Required(options.Requires, null));
        await master.SaveWorkspaceAsync(name, workspace, cancellationToken);
        terminal.Write($"Added the workspace '{name}'.");
    }

    public async Task EditWorkspaceAsync(string name, WorkspaceOptions options, CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        var before = Present(catalog.Workspaces, name, "workspace");
        var after = options.Any
            ? new WorkspaceInfo(options.Root ?? before.Root, options.Members is { Count: > 0 } ? Members(options.Members) : before.Members, Required(options.Requires, before.Requires))
            : ChooseWorkspace(catalog, before, options, "Give what to change with --root, --member or --require.");
        await master.SaveWorkspaceAsync(name, after, cancellationToken);
        terminal.Write($"Changed the workspace '{name}'.");
    }

    public Task RemoveWorkspaceAsync(string name, bool yes, CancellationToken cancellationToken) =>
        RemoveAsync($"the workspace '{name}'; its repositories stay", yes, () => master.RemoveWorkspaceAsync(name, cancellationToken));

    public async Task ListProjectsAsync(CancellationToken cancellationToken)
    {
        var projects = Projects(await master.GetCatalogAsync(cancellationToken));
        if (projects.Count == 0)
        {
            terminal.Write("There are no projects.");
            return;
        }

        List<string[]> rows = [["PROJECT", "REPOSITORIES", "WORKSPACES"]];
        rows.AddRange(projects.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[] { p.Key, Listed(p.Value.Repositories), Listed(p.Value.Workspaces) }));
        Table(rows);
    }

    public async Task AddProjectAsync(string name, IReadOnlyList<string>? repositories, IReadOnlyList<string>? workspaces, CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        Absent(Projects(catalog), name, "project");
        await master.SaveProjectAsync(name, InProject(catalog, null, repositories, workspaces), cancellationToken);
        terminal.Write($"Added the project '{name}'.");
    }

    public async Task EditProjectAsync(string name, IReadOnlyList<string>? repositories, IReadOnlyList<string>? workspaces, CancellationToken cancellationToken)
    {
        var catalog = await master.GetCatalogAsync(cancellationToken);
        var before = Present(Projects(catalog), name, "project");
        await master.SaveProjectAsync(name, InProject(catalog, before, repositories, workspaces), cancellationToken);
        terminal.Write($"Changed the project '{name}'.");
    }

    public Task RemoveProjectAsync(string name, bool yes, CancellationToken cancellationToken) =>
        RemoveAsync($"the project '{name}'; what is in it stays", yes, () => master.RemoveProjectAsync(name, cancellationToken));

    private static IReadOnlyDictionary<string, ProjectEntry> Projects(CatalogInfo catalog) => catalog.Projects ?? new Dictionary<string, ProjectEntry>();

    /// <summary>What a project is to hold: as given, or chosen from lists if nothing is.</summary>
    private ProjectEntry InProject(CatalogInfo catalog, ProjectEntry? before, IReadOnlyList<string>? repositories, IReadOnlyList<string>? workspaces)
    {
        if (repositories is { Count: > 0 } || workspaces is { Count: > 0 })
        {
            return new ProjectEntry(Required(repositories, before?.Repositories), Required(workspaces, before?.Workspaces));
        }

        Someone("Name what is in it with --repository and --workspace.");
        return new ProjectEntry(
            Chosen("Repositories in it", catalog.Repositories.Keys, before?.Repositories), Chosen("Workspaces in it", catalog.Workspaces.Keys, before?.Workspaces));

        IReadOnlyList<string> Chosen(string question, IEnumerable<string> names, IReadOnlyList<string>? there)
        {
            var choices = names.Order(StringComparer.Ordinal).Select(n => new Choice(n, Selected: there?.Contains(n) == true)).ToList();
            return choices.Count == 0 ? [] : terminal.Choose(question, choices);
        }
    }

    private async Task<IReadOnlyList<ProjectInfo>> ProjectsAsync(CatalogInfo catalog, string forge, string? name, RepositoryOptions options, CancellationToken cancellationToken)
    {
        // Nothing to ask the forge for.
        if (options is { Project: { } known, Url: { } url, BaseBranch: { } branch })
        {
            return [new ProjectInfo(known, url, branch)];
        }

        var projects = await master.GetProjectsAsync(forge, cancellationToken);
        if (options.Project is { } wanted)
        {
            return [projects.FirstOrDefault(p => string.Equals(p.Project, wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw new CliException($"The master's user cannot write to '{wanted}' on {forge}, or there is no such repository.")];
        }

        Someone("Name the repository on the forge with --project.");
        var free = projects.Where(p => !catalog.Repositories.Values.Any(r => r.Forge == forge && string.Equals(r.Project, p.Project, StringComparison.OrdinalIgnoreCase))).ToList();
        if (free.Count == 0)
        {
            throw new CliException($"{forge} has no further repository the master's user can write to: give it write access there first.");
        }

        var choices = free.OrderBy(p => p.Project, StringComparer.Ordinal).Select(p => new Choice(p.Project)).ToList();
        var chosen = name is null ? terminal.Choose("Repositories to add", choices) : [One($"Which one is '{name}'", choices, "")];
        return chosen.Count == 0 ? throw new CliException("Nothing was chosen, so nothing was added.") : [.. free.Where(p => chosen.Contains(p.Project))];
    }

    private WorkspaceInfo ChooseWorkspace(CatalogInfo catalog, WorkspaceInfo? before, WorkspaceOptions options, string alone)
    {
        Someone(alone);
        var names = catalog.Repositories.Keys.Order(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            throw new CliException("There are no repositories to make a workspace of: 'skipestro repository add' adds them.");
        }

        // The root there is comes first, where Enter takes it.
        var root = One("Root repository, which holds what the others share", [.. names.OrderByDescending(n => n == before?.Root).Select(n => new Choice(n))], alone);
        var members = Members(options.Members);
        if (members.Count == 0)
        {
            var chosen = terminal.Choose("Members inside it", [.. names.Where(n => n != root).Select(n => new Choice(n, Selected: before?.Members.ContainsKey(n) == true))]);
            members = chosen.ToDictionary(m => m, m => Ask($"Folder of {m} inside {root}", before?.Members.GetValueOrDefault(m) ?? m), StringComparer.Ordinal);
        }

        return new WorkspaceInfo(root, members, Required(options.Requires, before?.Requires));
    }

    private async Task TellForgeAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            var projects = await master.GetProjectsAsync(name, cancellationToken);
            terminal.Write($"Saved the forge '{name}'; the master can write to {projects.Count} repositories there.");
        }
        catch (CliException ex)
        {
            terminal.Write($"Saved the forge '{name}', but the master cannot use it yet: {ex.Message}");
        }
    }

    private async Task CheckAsync(string name, RepositoryInfo repository, CancellationToken cancellationToken)
    {
        // Over HTTPS the forge may give the master tokens for the workers, which then need nothing of their own.
        var token = repository.Forge is not null && repository.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? await master.TryGitTokenAsync(name, cancellationToken)
            : new GitTokenInfo(false);
        if (token.Error is { } error)
        {
            terminal.Write($"The master gets no token for the workers: {error}");
        }

        terminal.Write("Checking access from the workers...");
        var lines = await reach.CheckAsync(name, repository, token.Given || token.Error is not null, cancellationToken);
        foreach (var line in lines.DefaultIfEmpty("no workers yet"))
        {
            terminal.Write($"  {line}");
        }
    }

    private async Task RemoveAsync(string what, bool yes, Func<Task> remove)
    {
        if (!yes && !terminal.Confirm($"Remove {what}?"))
        {
            throw new CliException("Nothing was changed; --yes answers for you.");
        }

        await remove();
        terminal.Write("Removed.");
    }

    private static RepositoryInfo Made(RepositoryOptions options, string url, string branch, string? forge, string? project) => new(
        options.Url ?? url, options.BaseBranch ?? branch, Given(options.BranchTemplate), forge, project, Required(options.Requires, null));

    /// <summary>The names given, or those there were; a single empty one clears them.</summary>
    private static IReadOnlyList<string> Required(IReadOnlyList<string>? given, IReadOnlyList<string>? before) =>
        given is { Count: > 0 } ? [.. given.Where(r => r.Length > 0)] : before ?? [];

    private static Dictionary<string, string> Members(IReadOnlyList<string>? given)
    {
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parts in (given ?? []).Where(m => m.Length > 0).Select(m => m.Split('=', 2)))
        {
            if (!members.TryAdd(parts[0], parts.Length == 2 ? parts[1] : parts[0]))
            {
                throw new CliException($"The member '{parts[0]}' is given twice.");
            }
        }

        return members;
    }

    /// <summary>The last part of a project's path or a URL, without <c>.git</c>.</summary>
    private static string NameOf(string path)
    {
        var last = path.TrimEnd('/', '\\').Split('/', '\\', ':')[^1];
        return last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
    }

    private static T Present<T>(IReadOnlyDictionary<string, T> entries, string name, string kind) =>
        entries.TryGetValue(name, out var entry)
            ? entry
            : throw new CliException($"There is no {kind} '{name}'{(entries.Count == 0 ? "" : $"; there are {string.Join(", ", entries.Keys.Order(StringComparer.Ordinal))}")}.");

    private static void Absent<T>(IReadOnlyDictionary<string, T> entries, string name, string kind)
    {
        if (entries.ContainsKey(name))
        {
            throw new CliException($"There is a {kind} '{name}' already: 'skipestro {kind} edit {name}' changes it.");
        }
    }

    private void Someone(string alone)
    {
        if (!terminal.Interactive)
        {
            throw new CliException(alone);
        }
    }

    /// <summary>The only choice there is, or the one the person picks.</summary>
    private string One(string question, List<Choice> choices, string alone)
    {
        if (choices.Count == 1)
        {
            return choices[0].Name;
        }

        if (choices.Count > 0)
        {
            Someone(alone);
        }

        return choices.Count == 0 ? throw new CliException(alone) : terminal.ChooseOne(question, choices);
    }

    private string Required(string question, string alone) => terminal.Ask(question) is { Length: > 0 } answer ? answer : throw new CliException(alone);

    private string Token(string question, string alone) => terminal.AskSecret(question) is { Length: > 0 } token ? token : throw new CliException(alone);

    private string Ask(string question, string current) => terminal.Ask($"{question} [{current}]:") is { Length: > 0 } answer ? answer : current;

    private string? AskOptional(string question, string? current) =>
        terminal.Ask(string.IsNullOrEmpty(current) ? $"{question}, Enter for none:" : $"{question} [{current}], {Clear} for none:") switch
        {
            "" => current,
            Clear => "",
            var answer => answer,
        };

    private string[] AskList(string question, IReadOnlyList<string>? current) =>
        AskOptional($"{question}, separated by commas", string.Join(", ", current ?? [])) is { Length: > 0 } answer
            ? answer.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [""];

    private static string? Given(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string Listed(IReadOnlyList<string>? names) => names is { Count: > 0 } ? string.Join(", ", names) : "-";

    private void Table(List<string[]> rows)
    {
        var widths = Enumerable.Range(0, rows[0].Length - 1).Select(i => rows.Max(r => r[i].Length)).ToList();
        foreach (var row in rows)
        {
            terminal.Write(string.Join("  ", row.Select((cell, i) => i < widths.Count ? cell.PadRight(widths[i]) : cell)).TrimEnd());
        }
    }
}
