using System.CommandLine;
using System.CommandLine.Parsing;

namespace Skipestro.Cli.Catalog;

/// <summary>The commands <c>forge</c>, <c>repository</c>, <c>workspace</c> and <c>project</c> as they are typed.</summary>
internal static class CatalogCommandLine
{
    public static IEnumerable<Command> Create(Func<ParseResult, Func<CatalogCommands, Task>, Task<int>> run)
    {
        yield return Forge(run);
        yield return Repository(run);
        yield return Workspace(run);
        yield return Project(run);
    }

    /// <summary>Reads an address, which System.CommandLine has no parser for.</summary>
    public static Uri? Address(ArgumentResult given)
    {
        if (Uri.TryCreate(given.Tokens[0].Value, UriKind.Absolute, out var address))
        {
            return address;
        }

        given.AddError($"'{given.Tokens[0].Value}' is not an address such as http://localhost:5080.");
        return null;
    }

    private static Command Forge(Func<ParseResult, Func<CatalogCommands, Task>, Task<int>> run)
    {
        var name = new Argument<string>("name") { Description = "What the master is to call the forge." };
        var type = new Option<string?>("--type") { Description = "The kind of forge, as 'forge list' names it." };
        var url = new Option<string?>("--url") { Description = "Its web address." };
        var tokenFile = new Option<FileInfo?>("--token-file") { Description = "A file with the API token of the master's user there; without it the token is asked for." };
        var appId = new Option<string?>("--app-id") { Description = "The GitHub App the master is to sign in as, in place of a user." };
        var appKeyFile = new Option<FileInfo?>("--app-key-file") { Description = "The .pem file with that app's private key." };
        var authorName = new Option<string?>("--author-name") { Description = "The name the agents' commits are to be by." };
        var authorEmail = new Option<string?>("--author-email") { Description = "The e-mail address they are to be by, by which the forge tells whose they are." };
        var yes = Yes();

        var add = new Command("add", "Have the master work with a forge.") { name, type, url, tokenFile, appId, appKeyFile, authorName, authorEmail };
        add.SetAction((parsed, ct) => run(parsed, c => c.AddForgeAsync(
            parsed.GetValue(name)!, parsed.GetValue(type), parsed.GetValue(url), Token(parsed.GetValue(tokenFile)), App(parsed), parsed.GetValue(authorName), parsed.GetValue(authorEmail), ct)));
        var list = new Command("list", "List the forges, and the kinds the master could work with.");
        list.SetAction((parsed, ct) => run(parsed, c => c.ListForgesAsync(ct)));
        var edit = new Command("edit", "Change a forge's address, how the master signs in or whom commits are by.") { name, url, tokenFile, appId, appKeyFile, authorName, authorEmail };
        edit.SetAction((parsed, ct) => run(parsed, c => c.EditForgeAsync(
            parsed.GetValue(name)!, parsed.GetValue(url), Token(parsed.GetValue(tokenFile)), App(parsed), parsed.GetValue(authorName), parsed.GetValue(authorEmail), ct)));
        var remove = new Command("remove", "Have the master forget a forge no repository is on.") { name, yes };
        remove.SetAction((parsed, ct) => run(parsed, c => c.RemoveForgeAsync(parsed.GetValue(name)!, parsed.GetValue(yes), ct)));
        return new Command("forge", "Forges the master takes issues from and opens pull requests on.") { add, list, edit, remove };

        AppSignIn? App(ParseResult parsed)
        {
            var (id, key) = (parsed.GetValue(appId), Token(parsed.GetValue(appKeyFile)));
            return (id, key) switch
            {
                (null, null) => null,
                (_, null) => throw new CliException("Give the private key of the app with --app-key-file."),
                _ when parsed.GetValue(tokenFile) is not null => throw new CliException("The master signs in as a user, with --token-file, or as an app, with --app-id and --app-key-file, not as both."),
                _ => new AppSignIn(string.IsNullOrWhiteSpace(id) ? null : id.Trim(), key),
            };
        }
    }

    private static Command Repository(Func<ParseResult, Func<CatalogCommands, Task>, Task<int>> run)
    {
        var name = new Argument<string>("name") { Description = "The repository's name in the catalog." };
        var newName = new Argument<string?>("name") { Description = "Its name in the catalog; by default its own.", Arity = ArgumentArity.ZeroOrOne };
        var forge = new Option<string?>("--forge") { Description = "The forge it is on; empty for none." };
        var project = new Option<string?>("--project") { Description = "Its path on the forge, such as team/app; no project of the catalog." };
        var url = new Option<string?>("--url") { Description = "The URL workers clone it from and push to; by default the forge's SSH address." };
        var branch = new Option<string?>("--base") { Description = "The branch tasks start from; by default the forge's." };
        var template = new Option<string?>("--branch-template") { Description = "How its task branches are named, such as feature/{issue}-{slug}; empty for the master's." };
        var requires = Requires("A component every task with it needs");
        var unchecked_ = new Option<bool>("--no-check") { Description = "Do not try it from the workers' machines." };
        var yes = Yes();
        RepositoryOptions Options(ParseResult parsed) => new(
            parsed.GetValue(url), parsed.GetValue(branch), parsed.GetValue(template), parsed.GetValue(forge), parsed.GetValue(project), parsed.GetValue(requires));

        var add = new Command("add", "Add a repository to the catalog, or several chosen from those a forge has.") { newName, forge, project, url, branch, template, requires, unchecked_ };
        add.SetAction((parsed, ct) => run(parsed, c => c.AddRepositoryAsync(parsed.GetValue(newName), Options(parsed), !parsed.GetValue(unchecked_), ct)));
        var list = new Command("list", "List the repositories.");
        list.SetAction((parsed, ct) => run(parsed, c => c.ListRepositoriesAsync(ct)));
        var edit = new Command("edit", "Change a repository; without options its fields are asked for.") { name, forge, project, url, branch, template, requires, unchecked_ };
        edit.SetAction((parsed, ct) => run(parsed, c => c.EditRepositoryAsync(parsed.GetValue(name)!, Options(parsed), !parsed.GetValue(unchecked_), ct)));
        var check = new Command("check", "Try from every worker's machine whether its worker gets at the repository and may push to it.") { name };
        check.SetAction((parsed, ct) => run(parsed, c => c.CheckRepositoryAsync(parsed.GetValue(name)!, ct)));
        var remove = new Command("remove", "Take a repository out of the catalog that no workspace and no unfinished task needs.") { name, yes };
        remove.SetAction((parsed, ct) => run(parsed, c => c.RemoveRepositoryAsync(parsed.GetValue(name)!, parsed.GetValue(yes), ct)));
        return new Command("repository", "Repositories tasks can be put on.") { add, list, edit, check, remove };
    }

    private static Command Workspace(Func<ParseResult, Func<CatalogCommands, Task>, Task<int>> run)
    {
        var name = new Argument<string>("name") { Description = "The workspace's name." };
        var root = new Option<string?>("--root") { Description = "The repository that holds what the others share." };
        var members = new Option<string[]>("--member") { Description = "A repository inside it as name=folder, or its name alone for a folder of that name; may be repeated, and replaces those there were." };
        var requires = Requires("A component every task on it needs, beyond what its repositories do");
        var yes = Yes();
        WorkspaceOptions Options(ParseResult parsed) => new(parsed.GetValue(root), parsed.GetValue(members), parsed.GetValue(requires));

        var add = new Command("add", "Make a workspace of repositories in the catalog; without options they are chosen from lists.") { name, root, members, requires };
        add.SetAction((parsed, ct) => run(parsed, c => c.AddWorkspaceAsync(parsed.GetValue(name)!, Options(parsed), ct)));
        var list = new Command("list", "List the workspaces.");
        list.SetAction((parsed, ct) => run(parsed, c => c.ListWorkspacesAsync(ct)));
        var edit = new Command("edit", "Change a workspace; without options its repositories are chosen from lists.") { name, root, members, requires };
        edit.SetAction((parsed, ct) => run(parsed, c => c.EditWorkspaceAsync(parsed.GetValue(name)!, Options(parsed), ct)));
        var remove = new Command("remove", "Remove a workspace no unfinished task is on.") { name, yes };
        remove.SetAction((parsed, ct) => run(parsed, c => c.RemoveWorkspaceAsync(parsed.GetValue(name)!, parsed.GetValue(yes), ct)));
        return new Command("workspace", "Repositories worked on together.") { add, list, edit, remove };
    }

    private static Command Project(Func<ParseResult, Func<CatalogCommands, Task>, Task<int>> run)
    {
        var name = new Argument<string>("name") { Description = "The project's name." };
        var repositories = new Option<string[]>("--repository") { Description = "A repository of the catalog in it; may be repeated, and replaces those there were, an empty one with none." };
        var workspaces = new Option<string[]>("--workspace") { Description = "A workspace in it; may be repeated, and replaces those there were, an empty one with none." };
        var yes = Yes();

        var add = new Command("add", "Make a project; without options what is in it is chosen from lists.") { name, repositories, workspaces };
        add.SetAction((parsed, ct) => run(parsed, c => c.AddProjectAsync(parsed.GetValue(name)!, parsed.GetValue(repositories), parsed.GetValue(workspaces), ct)));
        var list = new Command("list", "List the projects.");
        list.SetAction((parsed, ct) => run(parsed, c => c.ListProjectsAsync(ct)));
        var edit = new Command("edit", "Change a project; without options what is in it is chosen from lists.") { name, repositories, workspaces };
        edit.SetAction((parsed, ct) => run(parsed, c => c.EditProjectAsync(parsed.GetValue(name)!, parsed.GetValue(repositories), parsed.GetValue(workspaces), ct)));
        var remove = new Command("remove", "Remove a project; what is in it stays.") { name, yes };
        remove.SetAction((parsed, ct) => run(parsed, c => c.RemoveProjectAsync(parsed.GetValue(name)!, parsed.GetValue(yes), ct)));
        return new Command("project", "Repositories and workspaces the panel in Herdr shows together.") { add, list, edit, remove };
    }

    private static Option<bool> Yes() => new("--yes", "-y") { Description = "Do not ask." };

    private static Option<string[]> Requires(string what) => new("--require") { Description = $"{what}; may be repeated, and replaces those there were, an empty one with none." };

    private static string? Token(FileInfo? file)
    {
        if (file is null)
        {
            return null;
        }

        try
        {
            return File.ReadAllText(file.FullName).Trim() is { Length: > 0 } token ? token : throw new CliException($"{file.FullName} is empty.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"The token cannot be read: {ex.Message}");
        }
    }
}
