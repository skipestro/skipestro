namespace AgentSwarm.Cli.Components;

/// <summary>What <c>worker apply</c> may do without asking.</summary>
/// <param name="Now">Close the worker though it has a task, which goes on afterwards.</param>
/// <param name="Purge">Have removed components take their data with them.</param>
/// <param name="Renew">The components to ask the secrets of anew.</param>
internal sealed record ApplyOptions(bool Yes = false, bool Now = false, bool Purge = false, IReadOnlyList<string>? Renew = null);

/// <summary>Describes workers and brings them to what their description says.</summary>
internal sealed class WorkerSetup(
    ITerminal terminal, WorkerMachine machine, IMaster master, ComponentLibrary library, WorkerDescriptions descriptions, TimeSpan? patience = null)
{
    private static readonly ComponentIndex Nothing = new(DateTimeOffset.MinValue, []);

    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(120);

    public async Task PlanAsync(string id, CancellationToken cancellationToken)
    {
        var description = descriptions.Read(id);
        var index = await IndexAsync(cancellationToken);
        var missing = WorkerPlan.Missing(description, index);
        Show(id, WorkerPlan.Make(description, index, await InspectAsync(id, description, index, cancellationToken), []), index);
        foreach (var (component, name, parameter) in missing)
        {
            terminal.Write($"  ? {component} needs {name}: {parameter.Description}");
        }
    }

    public async Task ApplyAsync(string id, ApplyOptions options, CancellationToken cancellationToken)
    {
        // All that can refuse, and all that is asked, comes before the worker is closed.
        var index = await IndexAsync(cancellationToken);
        var description = AskMissing(id, descriptions.Read(id), index);
        var worker = await InspectAsync(id, description, index, cancellationToken);
        var plan = WorkerPlan.Make(description, index, worker, options.Renew ?? []);
        if (!Show(id, plan, index))
        {
            return;
        }

        if (!options.Yes && !terminal.Confirm(worker.Running ? "Do this, closing the worker meanwhile?" : "Do this?"))
        {
            throw new CliException("Nothing was changed; --yes answers for you.");
        }

        var install = new List<ComponentToInstall>();
        foreach (var planned in plan.Install)
        {
            install.Add(ToInstall(planned, await library.DownloadAsync(planned.Component, cancellationToken)));
        }

        var first = plan.Install.Where(p => p.Change is null).Select(p => p.Component.Name).ToHashSet();
        if (first.Count > 0)
        {
            var found = await machine.FindAsync(description.Target, install.Where(c => first.Contains(c.Name)), cancellationToken);
            install = [.. install.Select(c => c with { Found = found.Contains(c.Name) })];
        }

        if (!worker.Running)
        {
            await ChangeAsync(id, description, plan, install, options, cancellationToken);
            terminal.Write($"The worker '{id}' is as described.");
            return;
        }

        if (!options.Now && await FindAsync(id, cancellationToken) is { Online: true, State: "Busy" or "Starting" })
        {
            throw new CliException($"The worker '{id}' has a task, so nothing was changed: run this again once it is done, or with --now to have the task go on afterwards.");
        }

        await master.ControlWorkerAsync(id, run: false, cancellationToken);
        var seen = (await FindAsync(id, cancellationToken))?.LastSeenAt;
        try
        {
            await ChangeAsync(id, description, plan, install, options, cancellationToken);
        }
        finally
        {
            // Also after a failure or Ctrl+C: it ran before.
            terminal.Write("Starting the worker...");
            await master.ControlWorkerAsync(id, run: true, CancellationToken.None);
        }

        await ReportAsync(id, description, seen, cancellationToken);
    }

    /// <summary>Has the person change what a worker is to serve and to have, and brings it to that.</summary>
    public async Task EditAsync(string id, ApplyOptions options, CancellationToken cancellationToken)
    {
        var description = descriptions.Read(id);
        if (!terminal.Interactive)
        {
            throw new CliException($"There is nobody to choose: change {descriptions.PathOf(id)} and run 'agentswarm worker apply {id}'.");
        }

        var index = await IndexAsync(cancellationToken);
        var repositories = await ChooseRepositoriesAsync(description.Repositories, cancellationToken);
        var workspaces = await ChooseWorkspacesAsync(description.Workspaces, cancellationToken);
        var components = ChooseComponents(index, description.Components.Keys);

        // What stays keeps its parameters.
        descriptions.Save(id, description with
        {
            Repositories = repositories,
            Workspaces = workspaces,
            Components = components.ToDictionary(c => c, c => description.Components.GetValueOrDefault(c) ?? new Dictionary<string, string>()),
        });
        terminal.Write($"Saved in {descriptions.PathOf(id)}; 'agentswarm worker apply {id}' brings the worker to it later if you do not go on now.");
        await ApplyAsync(id, options, cancellationToken);
    }

    /// <summary>The repositories a worker is to take tasks on, each alone, chosen from the master's catalog and those it has.</summary>
    public async Task<IReadOnlyList<string>> ChooseRepositoriesAsync(IReadOnlyList<string> current, CancellationToken cancellationToken) =>
        Choose("Repositories to take tasks on, each alone", await master.GetRepositoriesAsync(cancellationToken), current);

    /// <summary>The workspaces a worker is to take tasks on, chosen likewise.</summary>
    public async Task<IReadOnlyList<string>> ChooseWorkspacesAsync(IReadOnlyList<string> current, CancellationToken cancellationToken) =>
        Choose("Workspaces to take tasks on, with all their repositories", await master.GetWorkspacesAsync(cancellationToken), current);

    private IReadOnlyList<string> Choose(string question, IReadOnlyList<string> catalog, IReadOnlyList<string> current) =>
        terminal.Choose(
            question,
            [
                .. catalog.Select(name => new Choice(name, Selected: current.Contains(name))),
                .. current.Except(catalog).Select(name => new Choice(name, "not in the master's catalog", Selected: true)),
            ]);

    /// <summary>The components for a new worker, chosen from the published ones; none if none are published.</summary>
    public async Task<IReadOnlyList<string>> ChooseComponentsAsync(CancellationToken cancellationToken)
    {
        if (await library.ReadAsync(cancellationToken) is { } index)
        {
            return ChooseComponents(index, []);
        }

        terminal.Write("No components are published, so the worker gets none and no agent among them: see 'agentswarm components publish'.");
        return [];
    }

    private IReadOnlyList<string> ChooseComponents(ComponentIndex index, IEnumerable<string> current)
    {
        var has = current.ToHashSet();
        return terminal.Choose(
            "Components to equip it with, an agent among them",
            [
                .. index.Components.Select(c => new Choice(c.Name, c.Definition.Description, has.Contains(c.Name))),
                .. has.Where(c => index.Find(c) is null).Select(c => new Choice(c, "not published", Selected: true)),
            ]);
    }

    /// <summary>Writes the description of a worker from what it is.</summary>
    public async Task ExportAsync(string id, bool force, CancellationToken cancellationToken)
    {
        if (!force && descriptions.Has(id))
        {
            throw new CliException($"There is a description already, {descriptions.PathOf(id)}; --force replaces it.");
        }

        var tunnel = (await master.GetTunnelsAsync(cancellationToken)).FirstOrDefault(t => t.Name == id)
            ?? throw new CliException($"The master does not know the machine of '{id}': add it with 'agentswarm worker add <user@host>'.");
        await DescribeAsync(id, tunnel.Target, await library.ReadAsync(cancellationToken) ?? Nothing, cancellationToken);
    }

    /// <summary>Sees to it that a worker that was just added has a description, with the address it was added by and these components in it.</summary>
    public async Task DescribeAddedAsync(string id, string target, IReadOnlyList<string> components, CancellationToken cancellationToken)
    {
        if (!descriptions.Has(id))
        {
            var index = Nothing;
            try
            {
                index = await library.ReadAsync(cancellationToken) ?? Nothing;
            }
            catch (CliException ex) when (components.Count == 0)
            {
                terminal.Write($"The worker's components are not looked for: {ex.Message}");
            }

            await DescribeAsync(id, target, index, cancellationToken);
        }

        var description = descriptions.Read(id);
        if (description.Target != target)
        {
            terminal.Write($"Its description now has the address {target} in place of {description.Target}.");
            description = description with { Target = target };
            descriptions.Save(id, description);
        }

        foreach (var component in components.Where(c => !description.Components.ContainsKey(c)))
        {
            description = description.With(component, new Dictionary<string, string>());
            descriptions.Save(id, description);
        }
    }

    private async Task DescribeAsync(string id, string target, ComponentIndex index, CancellationToken cancellationToken)
    {
        var (values, present) = WorkerPlan.SettingsOf(index.Components);
        var worker = await machine.InspectAsync(target, values, present, cancellationToken);
        CheckId(id, target, worker);
        var description = new WorkerDescription(target, [.. worker.Repositories.Order(StringComparer.Ordinal)], worker.Workspaces, new Dictionary<string, IReadOnlyDictionary<string, string>>());
        foreach (var installed in worker.Components)
        {
            description = description.With(installed.Name, Chosen(index.Find(installed.Name), name => installed.Parameters.GetValueOrDefault(name)));
        }

        // Set up before there were components, or by hand.
        foreach (var component in index.Components.Where(c => !description.Components.ContainsKey(c.Name) && (c.Definition.Detect ?? []).Any(worker.Present.Contains)))
        {
            description = description.With(
                component.Name,
                Chosen(component, name => component.Definition.AllParameters[name].Setting is { } setting ? worker.Values.GetValueOrDefault(setting) : null));
        }

        descriptions.Save(id, description);
        terminal.Write($"Described the worker in {descriptions.PathOf(id)}; 'agentswarm worker apply {id}' brings it to what stands there.");
    }

    /// <summary>The parameters of a component that differ from its defaults.</summary>
    private static Dictionary<string, string> Chosen(PublishedComponent? component, Func<string, string?> valueOf) =>
        (component?.Definition.AllParameters ?? new Dictionary<string, ComponentParameter>())
            .Where(p => !p.Value.Secret && valueOf(p.Key) is { } value && value != p.Value.Default)
            .ToDictionary(p => p.Key, p => valueOf(p.Key)!);

    private async Task<ComponentIndex> IndexAsync(CancellationToken cancellationToken) =>
        await library.ReadAsync(cancellationToken)
            ?? throw new CliException("No components are published: do so with 'agentswarm components publish <folder>'.");

    private async Task<InstalledWorker> InspectAsync(string id, WorkerDescription description, ComponentIndex index, CancellationToken cancellationToken)
    {
        var (values, present) = WorkerPlan.SettingsOf(index.Components.Where(c => description.Components.ContainsKey(c.Name)));
        var worker = await machine.InspectAsync(description.Target, values, present, cancellationToken);
        CheckId(id, description.Target, worker);
        return worker;
    }

    private static void CheckId(string id, string target, InstalledWorker worker)
    {
        if (worker.WorkerId != id)
        {
            throw new CliException($"The worker on {target} is '{worker.WorkerId}', not '{id}'.");
        }
    }

    /// <summary>Asks for the parameters without a value and keeps the answers in the description.</summary>
    private WorkerDescription AskMissing(string id, WorkerDescription description, ComponentIndex index)
    {
        foreach (var (component, name, parameter) in WorkerPlan.Missing(description, index))
        {
            var value = terminal.Ask($"{component}, {name} ({parameter.Description}):");
            if (value.Length == 0)
            {
                throw new CliException($"'{component}' needs '{name}': set it in {descriptions.PathOf(id)}.");
            }

            description = description.With(component, new Dictionary<string, string>(description.Components[component]) { [name] = value });
            descriptions.Save(id, description);
        }

        return description;
    }

    private ComponentToInstall ToInstall(PlannedComponent planned, byte[] package)
    {
        var known = planned.Component.Definition.AllParameters;
        var settings = planned.Parameters.Where(p => known[p.Key].Setting is not null).ToDictionary(p => known[p.Key].Setting!, p => p.Value);
        foreach (var name in planned.Secrets)
        {
            var parameter = known[name];
            var value = terminal.AskSecret($"{planned.Component.Name}, {name} ({parameter.Description}){(parameter.Optional ? ", Enter to skip" : "")}:");
            if (value.Length > 0)
            {
                settings[parameter.Setting!] = value;
            }
            else if (!parameter.Optional)
            {
                throw new CliException($"'{planned.Component.Name}' needs '{name}', which is only asked for at a terminal. Nothing was changed.");
            }
        }

        return new ComponentToInstall(
            planned.Component.Name, planned.Component.Sha256, package, planned.Parameters, settings, [.. known.Values.Where(p => p.Secret).Select(p => p.Setting!)]);
    }

    private async Task ChangeAsync(
        string id, WorkerDescription description, WorkerPlan plan, IReadOnlyList<ComponentToInstall> install, ApplyOptions options, CancellationToken cancellationToken)
    {
        try
        {
            await machine.ApplyAsync(description.Target, [.. plan.Remove.Select(c => c.Name)], install, description.Repositories, description.Workspaces, options.Purge, cancellationToken);
        }
        catch (WorkerMachineException ex) when (ex.ToPrepare is { } component)
        {
            throw new CliException(
                $"{ex.Message} Have it done with\n  agentswarm components prepare {component} --worker {id} --target <administrator>@<the machine>\nand run this again.");
        }
    }

    /// <summary>Waits for the worker that was just started and tells how its components are.</summary>
    /// <param name="seen">When the worker was last seen before it was closed; it shows online for a while after that.</param>
    private async Task ReportAsync(string id, WorkerDescription description, DateTimeOffset? seen, CancellationToken cancellationToken)
    {
        terminal.Write("Waiting for the worker to register...");
        var deadline = DateTime.UtcNow + _patience;
        WorkerInfo? worker;
        while ((worker = await FindAsync(id, cancellationToken)) is not { Online: true } || worker.LastSeenAt == seen)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new CliException($"The components are installed, but the worker '{id}' has not registered with the master; its terminal in Herdr says why.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        foreach (var name in description.Components.Keys)
        {
            terminal.Write(worker.Components?.FirstOrDefault(c => c.Name == name) switch
            {
                null => $"  {name}: the worker does not tell of it",
                { Problem: { } problem } => $"  {name}: not ready, {problem}",
                var ready => $"  {name}: ready {ready.Version}".TrimEnd(),
            });
        }
    }

    private bool Show(string id, WorkerPlan plan, ComponentIndex index)
    {
        if (plan.IsEmpty)
        {
            terminal.Write($"The worker '{id}' is as described.");
            return false;
        }

        terminal.Write($"To do on '{id}', with the components published {index.PublishedAt.ToLocalTime():yyyy-MM-dd HH:mm}:");
        foreach (var line in plan.Lines())
        {
            terminal.Write(line);
        }

        return true;
    }

    private async Task<WorkerInfo?> FindAsync(string id, CancellationToken cancellationToken) =>
        (await master.GetWorkersAsync(cancellationToken)).FirstOrDefault(w => w.Id == id);
}
