using AgentSwarm.Master.Catalog;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// One repository of a task's working copy: where it goes, its base branch if not the catalog's and the name of
/// its task branch if one was given rather than left to the template.
/// </summary>
public sealed record TargetRepository(string Repository, string Path, string? BaseBranch = null, string? Branch = null);

/// <summary>
/// A repository of a new task with the name of its task branch, and why its template did not make that name, if it
/// did not.
/// </summary>
public sealed record NamedRepository(TargetRepository Repository, string Branch, string? NotFromTemplate = null);

/// <summary>
/// What a task works on, a repository alone or a whole workspace, and the repositories of its working copy: the one
/// repository, or the workspace's root and after it all its members.
/// </summary>
public sealed record TaskTarget(string? Workspace, IReadOnlyList<TargetRepository> Repositories)
{
    /// <summary>A repository worked on alone.</summary>
    public static TaskTarget Alone(string repository) => new(null, [new TargetRepository(repository, "")]);

    /// <summary>The repository at the top of the working copy.</summary>
    public string Top => Repositories[0].Repository;
}

/// <summary>Works out a task's working copy from the catalog.</summary>
public static class TaskTargets
{
    /// <summary>
    /// The working copy of a task on a repository or on a workspace, of which exactly one is to be named.
    /// Returns the errors instead when the request does not fit the catalog or a given branch name is no good.
    /// </summary>
    public static (TaskTarget? Target, IReadOnlyList<string> Errors) Resolve(
        CatalogContent catalog,
        string? repository,
        string? workspace = null,
        IReadOnlyDictionary<string, string>? baseBranches = null,
        IReadOnlyDictionary<string, string>? branches = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        repository = Given(repository);
        workspace = Given(workspace);
        if ((repository is null) == (workspace is null))
        {
            return (null, [repository is null ? "Name a repository or a workspace." : "A task is on a repository or on a workspace, not on both."]);
        }

        if (repository is not null && !catalog.Repositories.ContainsKey(repository))
        {
            return (null, [$"Repository '{repository}' is not in the catalog."]);
        }

        CatalogWorkspace? entry = null;
        if (workspace is not null && !catalog.Workspaces.TryGetValue(workspace, out entry))
        {
            return (null, [$"Workspace '{workspace}' is not in the catalog."]);
        }

        var errors = new List<string>();
        List<TargetRepository> repositories = entry is null
            ? [new TargetRepository(repository!, "")]
            : [
                new TargetRepository(entry.Root, ""),
                .. entry.Members.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => new TargetRepository(m.Key, m.Value)),
            ];
        foreach (var (name, branch) in baseBranches ?? new Dictionary<string, string>())
        {
            var index = repositories.FindIndex(r => r.Repository == name);
            if (index < 0)
            {
                errors.Add($"'{name}' is not part of this task, so it takes no base branch.");
            }
            else if (!string.IsNullOrWhiteSpace(branch))
            {
                repositories[index] = repositories[index] with { BaseBranch = branch.Trim() };
            }
        }

        foreach (var (name, branch) in branches ?? new Dictionary<string, string>())
        {
            var index = repositories.FindIndex(r => r.Repository == name);
            if (index < 0)
            {
                errors.Add($"'{name}' is not part of this task, so it takes no branch name.");
            }
            else if (!string.IsNullOrWhiteSpace(branch))
            {
                var checkedName = BranchNames.Check(branch);
                if (checkedName.Name is null)
                {
                    errors.Add($"Branch for '{name}': {checkedName.Reason}.");
                }
                else
                {
                    repositories[index] = repositories[index] with { Branch = checkedName.Name };
                }
            }
        }

        return errors.Count > 0 ? (null, errors) : (new TaskTarget(workspace, repositories), []);
    }

    /// <summary>
    /// Why a task on the workspace cannot come from an issue of the repository, or null if it can: an issue concerns
    /// its own repository, so a workspace without it is not the one that was meant.
    /// </summary>
    public static string? IssueError(CatalogContent catalog, string workspace, string repository)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Workspaces.GetValueOrDefault(workspace) is { } entry && entry.Root != repository && !entry.Members.ContainsKey(repository)
            ? $"The issue's repository '{repository}' is not in the workspace '{workspace}'."
            : null;
    }

    private static string? Given(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();
}
