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

/// <summary>What a task works on: its workspace, if any, and the repositories of its working copy, root first.</summary>
public sealed record TaskTarget(string? Workspace, IReadOnlyList<TargetRepository> Repositories)
{
    /// <summary>A repository worked on alone.</summary>
    public static TaskTarget Alone(string repository) => new(null, [new TargetRepository(repository, "")]);
}

/// <summary>Works out a task's working copy from the catalog.</summary>
public static class TaskTargets
{
    /// <summary>
    /// The workspace a repository's own tasks run in: the one its catalog entry names, else the one
    /// whose root it is; null for a repository worked on alone.
    /// </summary>
    public static string? HomeWorkspace(MasterOptions options, string repository)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Repositories.TryGetValue(repository, out var entry) && !string.IsNullOrWhiteSpace(entry.Workspace))
        {
            return entry.Workspace;
        }

        return options.Workspaces
            .Where(w => w.Value.Root == repository)
            .Select(w => w.Key)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// The working copy of a task on <paramref name="repository"/>, run in its home workspace: the root,
    /// the requested members (for a task in the root that requests none, the workspace's default
    /// members; for a task in a member, that member too) and every member their tests need.
    /// Returns the errors instead when the request does not fit the catalog or a given branch name is no good.
    /// </summary>
    public static (TaskTarget? Target, IReadOnlyList<string> Errors) Resolve(
        MasterOptions options,
        string repository,
        IEnumerable<string>? members = null,
        IReadOnlyDictionary<string, string>? baseBranches = null,
        IReadOnlyDictionary<string, string>? branches = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (!options.Repositories.ContainsKey(repository))
        {
            return (null, [$"Repository '{repository}' is not in the catalog."]);
        }

        var requested = (members ?? []).Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var home = HomeWorkspace(options, repository);
        List<TargetRepository> repositories;
        if (home is null || !options.Workspaces.TryGetValue(home, out var workspace))
        {
            if (requested.Count > 0)
            {
                errors.Add($"Repository '{repository}' is in no workspace, so a task on it has no members.");
            }

            home = null;
            repositories = [new TargetRepository(repository, "")];
        }
        else
        {
            errors.AddRange(requested.Where(m => !workspace.Members.ContainsKey(m)).Select(m => $"'{m}' is not a member of workspace '{home}'."));
            var chosen = new HashSet<string>(requested.Where(workspace.Members.ContainsKey), StringComparer.Ordinal);
            if (repository != workspace.Root)
            {
                chosen.Add(repository);
            }
            else if (chosen.Count == 0)
            {
                chosen.UnionWith(workspace.DefaultMembers);
            }

            var pending = new Queue<string>(chosen);
            while (pending.TryDequeue(out var member))
            {
                foreach (var needed in workspace.TestDependencies.GetValueOrDefault(member) ?? [])
                {
                    if (chosen.Add(needed))
                    {
                        pending.Enqueue(needed);
                    }
                }
            }

            repositories = [new TargetRepository(workspace.Root, "")];
            repositories.AddRange(chosen
                .Where(workspace.Members.ContainsKey)
                .Order(StringComparer.Ordinal)
                .Select(m => new TargetRepository(m, workspace.Members[m])));
        }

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

        return errors.Count > 0 ? (null, errors) : (new TaskTarget(home, repositories), []);
    }

    /// <summary>The members of the task's workspace that its working copy leaves out.</summary>
    public static IReadOnlyList<string> LeftOut(MasterOptions options, string workspace, IEnumerable<string> present)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Workspaces.TryGetValue(workspace, out var entry))
        {
            return [];
        }

        var have = present.ToHashSet(StringComparer.Ordinal);
        return entry.Members.Keys.Where(m => !have.Contains(m)).Order(StringComparer.Ordinal).ToList();
    }
}
