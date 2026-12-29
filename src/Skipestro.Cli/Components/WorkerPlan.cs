namespace Skipestro.Cli.Components;

/// <summary>A component to install or install again, and why.</summary>
/// <param name="Parameters">All that have a value, but for the secrets.</param>
/// <param name="Secrets">The parameters to ask for.</param>
internal sealed record PlannedComponent(PublishedComponent Component, string? Change, IReadOnlyDictionary<string, string> Parameters, IReadOnlyList<string> Secrets);

/// <summary>What has to be done for a worker to be what its description says.</summary>
internal sealed record WorkerPlan(
    IReadOnlyList<PlannedComponent> Install,
    IReadOnlyList<InstalledComponent> Remove,
    IReadOnlyList<string> AddRepositories,
    IReadOnlyList<string> RemoveRepositories,
    IReadOnlyList<string> AddWorkspaces,
    IReadOnlyList<string> RemoveWorkspaces)
{
    /// <summary>That the worker comes to take tasks on all of the catalog, or no longer does; null where neither changes.</summary>
    public string? Reach { get; init; }

    public bool IsEmpty => Install.Count + Remove.Count + AddRepositories.Count + RemoveRepositories.Count + AddWorkspaces.Count + RemoveWorkspaces.Count == 0;

    /// <summary>The settings a machine has to be asked for, by value and by presence, to plan for these components or to describe it.</summary>
    public static (IReadOnlyList<string> Values, IReadOnlyList<string> Present) SettingsOf(IEnumerable<PublishedComponent> components)
    {
        var definitions = components.Select(c => c.Definition).ToList();
        var parameters = definitions.SelectMany(d => d.AllParameters.Values).Where(p => p.Setting is not null).ToLookup(p => p.Secret, p => p.Setting!);
        return ([.. parameters[false].Distinct()], [.. parameters[true].Concat(definitions.SelectMany(d => d.Detect ?? [])).Distinct()]);
    }

    /// <summary>The parameters a person has to give before anything can be planned, by component.</summary>
    public static IReadOnlyList<(string Component, string Name, ComponentParameter Parameter)> Missing(WorkerDescription description, ComponentIndex index) =>
        [
            .. from given in description.Components
               from parameter in Find(index, given.Key).Definition.AllParameters
               where parameter.Value is { Secret: false, Optional: false, Default: null } && string.IsNullOrWhiteSpace(given.Value.GetValueOrDefault(parameter.Key))
               select (given.Key, parameter.Key, parameter.Value),
        ];

    /// <param name="renew">The components whose secrets are to be asked for though they are there.</param>
    public static WorkerPlan Make(WorkerDescription description, ComponentIndex index, InstalledWorker worker, IReadOnlyCollection<string> renew)
    {
        if (renew.FirstOrDefault(name => !description.Components.ContainsKey(name)) is { } other)
        {
            throw new CliException($"The worker's description has no component '{other}'.");
        }

        var install = new List<PlannedComponent>();
        foreach (var (name, given) in description.Components)
        {
            var published = Find(index, name);
            var known = published.Definition.AllParameters;
            foreach (var parameter in given.Keys)
            {
                if (!known.TryGetValue(parameter, out var meant))
                {
                    throw new CliException($"'{name}' has no parameter '{parameter}'{(known.Count == 0 ? "" : $"; it takes {string.Join(", ", known.Keys)}")}.");
                }

                if (meant.Secret)
                {
                    throw new CliException($"'{parameter}' of '{name}' is a secret: take it out of the description, it is asked for.");
                }
            }

            var parameters = published.ParametersWith(given);
            var installed = worker.Components.FirstOrDefault(c => c.Name == name);
            var absent = known.Where(p => p.Value.Secret && !worker.Present.Contains(p.Value.Setting!)).ToList();
            var change = installed is null ? null
                : installed.Pending ? "its installation did not finish"
                : installed.Hash != published.Sha256 ? "changed since"
                : !Same(installed.Parameters, parameters) ? "other parameters"
                : absent.Any(p => !p.Value.Optional) ? $"lacks {string.Join(", ", absent.Where(p => !p.Value.Optional).Select(p => p.Key))}"
                : renew.Contains(name) ? "new secrets"
                : "";
            if (change != "")
            {
                // An optional one is offered once, with the component.
                var secrets = renew.Contains(name) ? known.Where(p => p.Value.Secret) : absent.Where(p => installed is null || !p.Value.Optional);
                install.Add(new PlannedComponent(published, change, parameters, [.. secrets.Select(p => p.Key)]));
            }
        }

        return new WorkerPlan(
            install,
            [.. worker.Components.Where(c => !description.Components.ContainsKey(c.Name))],
            [.. description.Repositories.Except(worker.Repositories, StringComparer.OrdinalIgnoreCase)],
            [.. worker.Repositories.Except(description.Repositories, StringComparer.OrdinalIgnoreCase)],
            [.. description.Workspaces.Except(worker.Workspaces, StringComparer.Ordinal)],
            [.. worker.Workspaces.Except(description.Workspaces, StringComparer.Ordinal)])
        {
            Reach = (worker.Repositories.Count + worker.Workspaces.Count, description.Repositories.Count + description.Workspaces.Count) switch
            {
                (> 0, 0) => "takes tasks on everything in the catalog, whatever is added to it",
                (0, > 0) => "takes tasks on nothing else any more",
                _ => null,
            },
        };
    }

    public IEnumerable<string> Lines()
    {
        foreach (var component in Remove)
        {
            yield return $"  - {component.Name}{(component.Adopted ? " (was there before, so only its settings go)" : "")}";
        }

        foreach (var (component, change, _, secrets) in Install)
        {
            yield return $"  {(change is null ? "+" : "~")} {component.Name}{(change is null ? "" : $" ({change})")}{(secrets.Count == 0 ? "" : $", asks for {string.Join(", ", secrets)}")}";
        }

        foreach (var repository in AddRepositories)
        {
            yield return $"  + repository {repository}";
        }

        foreach (var repository in RemoveRepositories)
        {
            yield return $"  - repository {repository}";
        }

        foreach (var workspace in AddWorkspaces)
        {
            yield return $"  + workspace {workspace}";
        }

        foreach (var workspace in RemoveWorkspaces)
        {
            yield return $"  - workspace {workspace}";
        }

        if (Reach is not null)
        {
            yield return $"  ! {Reach}";
        }
    }

    private static PublishedComponent Find(ComponentIndex index, string name) =>
        index.Find(name) ?? throw new CliException($"No component '{name}' is published; there are {string.Join(", ", index.Components.Select(c => c.Name))}.");

    private static bool Same(IReadOnlyDictionary<string, string> one, IReadOnlyDictionary<string, string> other) =>
        one.Count == other.Count && one.All(p => other.GetValueOrDefault(p.Key) == p.Value);
}
