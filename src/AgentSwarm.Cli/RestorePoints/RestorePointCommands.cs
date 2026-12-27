using System.Text.Json;
using AgentSwarm.Cli.Catalog;
using AgentSwarm.Cli.Masters;
using AgentSwarm.Cli.Upgrades;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Cli.RestorePoints;

/// <summary>
/// Keeps the whole swarm as it is, and brings it back to that. Master and workers count their messages together, so neither can go
/// back alone: all or nobody, and nothing is begun while a machine cannot be reached.
/// </summary>
/// <param name="masterVersion">What the master answers, null if it does not.</param>
/// <param name="patience">How long the master is waited for after it was started.</param>
internal sealed class RestorePointCommands(
    ITerminal terminal,
    IPrograms programs,
    InstalledCommand command,
    RestorePointStore store,
    IMaster master,
    ICatalogMaster catalog,
    MasterCommands masterCommands,
    WorkerRestore machines,
    DashboardInstaller dashboard,
    Func<CancellationToken, Task<string?>> masterVersion,
    TimeProvider timeProvider,
    TimeSpan? patience = null)
{
    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(60);

    /// <summary>Throws while a rollback was cut short: until it is through, parts of the swarm are of different times.</summary>
    public void CheckFinished()
    {
        if (store.Read()?.Rollback is not null)
        {
            throw new CliException("A rollback was begun and is not through: run agentswarm rollback to go on with it.");
        }
    }

    /// <summary>Makes the restore point, in place of one there may be. The workers stay closed, unless it fails.</summary>
    /// <returns>The workers to start again with <see cref="StartAsync"/>.</returns>
    public async Task<IReadOnlyList<string>> SaveAsync(bool yes, CancellationToken cancellationToken)
    {
        using var turn = store.Lock();
        CheckFinished();
        var version = Brief(command.Version);
        if (masterCommands.InstalledVersion is not { } installed)
        {
            throw new CliException("There is no master on this machine: a restore point is made where the master is.");
        }

        if (!SemVersion.AreSame(installed, version))
        {
            throw new CliException($"The master is at version {Brief(installed)} and this command at {version}: run agentswarm upgrade without a restore point first.");
        }

        var workers = await FindWorkersAsync(version, cancellationToken);
        var id = Guid.NewGuid().ToString("N");
        await CheckAsync(workers.Select(w => (w.Name, w.Target)), async (name, target) =>
        {
            var worker = workers.First(w => w.Name == name);
            var spot = await machines.InspectAsync(target, null, worker.Version, cancellationToken);
            return spot.WorkerId != name ? $"{target} has the worker '{spot.WorkerId}'"
                : !spot.HasVersion ? $"version {worker.Version} is not installed there"
                : spot.Running && !worker.Ran ? "it was started by hand; close it"
                : spot.Free < spot.Needed ? $"a restore point takes {spot.Needed >> 20} MB there, and {spot.Free >> 20} MB are free"
                : null;
        });

        var before = store.Read();
        var question = "Make a restore point? The master and its workers are closed for a moment"
            + (before is null ? "." : $", and the restore point of version {before.Version} from {When(before)} is given up.");
        if (!yes && !terminal.Confirm(question))
        {
            throw new CliException("Nothing was changed; --yes answers the question.");
        }

        List<string> ran = [.. workers.Where(w => w.Ran).Select(w => w.Name)];
        try
        {
            foreach (var name in ran)
            {
                terminal.Write($"Closing the worker '{name}'.");
                await master.ControlWorkerAsync(name, run: false, cancellationToken);
            }

            foreach (var worker in workers)
            {
                terminal.Write($"Keeping the program and database of '{worker.Name}'.");
                await machines.SaveAsync(worker.Target, id, worker.Version, cancellationToken);
            }

            ProgramFolder.Copy(command.Folder, store.CommandOf(id));
            var tasks = await master.GetTasksAsync(cancellationToken);
            var point = new RestorePoint(
                id,
                timeProvider.GetUtcNow(),
                version,
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(command.Folder)),
                workers,
                [.. tasks.Select(t => new SavedTask(t.Id, t.Title, t.UpdatedAt))],
                await CatalogAsync(cancellationToken));
            await masterCommands.SavePointAsync(id, cancellationToken);
            store.Write(point);
        }
        catch
        {
            await StartAsync(ran);
            throw;
        }

        store.Prune(id);
        foreach (var worker in workers)
        {
            await TryAsync(() => machines.PruneAsync(worker.Target, id, CancellationToken.None), "An earlier restore point is still there");
        }

        terminal.Write($"Made a restore point of version {version}; agentswarm rollback goes back to it.");
        return ran;
    }

    /// <summary>Has the master start these workers. One that does not start is told of and holds up no other.</summary>
    public async Task StartAsync(IReadOnlyList<string> workers)
    {
        if (workers.Count == 0)
        {
            return;
        }

        // Also after Ctrl+C: they ran before.
        for (var waited = TimeSpan.Zero; await masterVersion(CancellationToken.None) is null && waited < _patience; waited += TimeSpan.FromSeconds(1))
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        foreach (var name in workers)
        {
            terminal.Write($"Starting the worker '{name}'.");
            await TryAsync(() => master.ControlWorkerAsync(name, run: true, CancellationToken.None), $"Start it later with agentswarm worker start {name}");
        }
    }

    /// <summary>Goes back to the restore point, or on with going back.</summary>
    /// <param name="further">The options for the restore point's own command, which does it: it knows what it kept, and how.</param>
    public async Task<int> RollbackAsync(bool yes, IReadOnlyList<string> further, CancellationToken cancellationToken)
    {
        var point = store.Read() ?? throw new CliException("There is no restore point: agentswarm upgrade --restore-point makes one.");
        var kept = command with { Folder = store.CommandOf(point.Id) };
        if (!SamePath(kept.Folder, command.Folder))
        {
            return await programs.RunHereAsync(kept.Program, ["rollback", .. yes ? (string[])["--yes"] : [], .. further], cancellationToken);
        }

        using var turn = store.Lock();
        var begins = point.Rollback is null;
        if (begins)
        {
            point = await BeginAsync(point, yes, cancellationToken);
        }
        else
        {
            terminal.Write($"Going on with the rollback to version {point.Version}.");
        }

        if (point.Rollback!.Step == RollbackStep.Begun)
        {
            var closed = await CloseAsync(point, cancellationToken);
            terminal.Write("Putting the master back, as an administrator.");
            try
            {
                await masterCommands.RestorePointAsync(point.Id, point.Rollback.Id, cancellationToken);
            }
            catch (NotElevatedException) when (begins)
            {
                // Nothing has changed yet; a try before may have got further.
                store.Write(point with { Rollback = null });
                await StartAsync(closed);
                throw;
            }

            point = Done(point, RollbackStep.MasterBack);
        }

        if (point.Rollback!.Step == RollbackStep.MasterBack)
        {
            foreach (var worker in point.Workers)
            {
                terminal.Write($"Putting the worker '{worker.Name}' back.");
                await machines.RestoreAsync(worker.Target, point.Id, point.Rollback.Id, cancellationToken);
            }

            foreach (var (name, target) in point.Rollback.Added)
            {
                await machines.ResetAsync(target, point.Rollback.Id, cancellationToken);
                terminal.Write($"The master does not know '{name}' any more; it stays closed until agentswarm worker add {target}.");
            }

            point = Done(point, RollbackStep.WorkersBack);
        }

        await StartAsync([.. point.Workers.Where(w => w.Ran).Select(w => w.Name)]);
        var folder = new ProgramFolder(point.CommandFolder);
        using (folder.Lock())
        {
            folder.Fill(command.Folder);
            folder.Replace();
        }

        if (dashboard.Revision is not null)
        {
            await dashboard.InstallAsync(cancellationToken);
        }

        store.Write(point with { Rollback = null });
        terminal.Write($"All is back at version {point.Version}. The restore point stays until agentswarm restore-point remove, or until another is made.");
        return 0;
    }

    public void Show()
    {
        if (store.Read() is not { } point)
        {
            terminal.Write("There is no restore point.");
            return;
        }

        terminal.Write($"Version {point.Version}, from {When(point)}, with {point.Tasks.Count} tasks.");
        foreach (var worker in point.Workers)
        {
            terminal.Write($"  {worker.Name}  {worker.Version}  {worker.Target}");
        }

        if (point.Rollback is not null)
        {
            terminal.Write("A rollback to it was begun and is not through: run agentswarm rollback to go on with it.");
        }
    }

    public async Task RemoveAsync(bool yes, CancellationToken cancellationToken)
    {
        using var turn = store.Lock();
        var point = store.Read() ?? throw new CliException("There is no restore point.");
        var question = $"Remove the restore point of version {point.Version} from {When(point)}?"
            + (point.Rollback is null ? "" : " A rollback to it is not through and can then not go on: master and workers may be of different times.");
        if (!yes && !terminal.Confirm(question))
        {
            throw new CliException("Nothing was removed; --yes answers the question.");
        }

        await masterCommands.RemovePointsAsync(cancellationToken);
        foreach (var worker in point.Workers)
        {
            await TryAsync(() => machines.PruneAsync(worker.Target, null, cancellationToken), $"What '{worker.Name}' kept stays there until the next restore point");
        }

        store.Remove();
        terminal.Write("The restore point is removed.");
    }

    /// <summary>The workers the master runs, all at rest and at their version.</summary>
    private async Task<List<SavedWorker>> FindWorkersAsync(string version, CancellationToken cancellationToken)
    {
        var tunnels = (await master.GetTunnelsAsync(cancellationToken)).ToDictionary(t => t.Name);
        var found = new List<SavedWorker>();
        var problems = new List<string>();
        var workers = await master.GetWorkersAsync(cancellationToken);
        problems.AddRange(tunnels.Keys.Except(workers.Select(w => w.Id)).Select(name => $"{name}: it has never been at the master; start it, or remove it with agentswarm worker remove"));
        foreach (var worker in workers)
        {
            if (!tunnels.TryGetValue(worker.Id, out var tunnel))
            {
                if (worker.Online)
                {
                    problems.Add($"{worker.Id}: the master does not run it, so it cannot go back; close it, or add it with agentswarm worker add");
                }

                continue;
            }

            var own = Brief(worker.Version ?? "");
            if (IsBusy(worker))
            {
                problems.Add($"{worker.Id}: it has a task");
            }
            else if (tunnel.Runs && !SemVersion.AreSame(own, version))
            {
                problems.Add($"{worker.Id}: it is still at version {own}; wait for its update");
            }

            found.Add(new SavedWorker(worker.Id, tunnel.Target, own, tunnel.Runs));
        }

        Refuse(problems);
        return found;
    }

    private static bool IsBusy(WorkerInfo worker) => worker.State is "Busy" or "Starting";

    /// <summary>All that can refuse, and the question, before anything is changed.</summary>
    private async Task<RestorePoint> BeginAsync(RestorePoint point, bool yes, CancellationToken cancellationToken)
    {
        IReadOnlyList<TunnelInfo> tunnels = [];
        HashSet<string> busy = [];
        if (await masterVersion(cancellationToken) is null)
        {
            terminal.Write("The master does not answer, so what going back loses cannot be told, nor which workers were added since or have a task.");
        }
        else
        {
            tunnels = await master.GetTunnelsAsync(cancellationToken);
            busy = [.. (await master.GetWorkersAsync(cancellationToken)).Where(IsBusy).Select(w => w.Id)];
            await ShowLossAsync(point, cancellationToken);
        }

        var added = tunnels.Where(t => point.Workers.All(w => w.Name != t.Name)).ToDictionary(t => t.Name, t => t.Target);
        foreach (var name in added.Keys)
        {
            terminal.Write($"  The worker '{name}' was added since: it is closed and has to be added again.");
        }

        await CheckAsync(point.Workers.Select(w => (w.Name, w.Target)).Concat(added.Select(a => (a.Key, a.Value))), async (name, target) =>
        {
            // Its session would outlive the closed worker, and no database would know of it.
            if (busy.Contains(name))
            {
                return "it has a task; stop that first";
            }

            var spot = await machines.InspectAsync(target, point.Id, null, cancellationToken);
            return spot.WorkerId != name ? $"{target} has the worker '{spot.WorkerId}'"
                : !spot.HasPoint && !added.ContainsKey(name) ? "its part of the restore point is not there any more"
                : null;
        });

        if (!yes && !terminal.Confirm($"Go back to version {point.Version} from {When(point)}, with the databases of that time?"))
        {
            throw new CliException("Nothing was changed; --yes answers the question.");
        }

        point = point with { Rollback = new Rollback(Guid.NewGuid().ToString("N"), RollbackStep.Begun, added) };
        store.Write(point);
        return point;
    }

    private async Task ShowLossAsync(RestorePoint point, CancellationToken cancellationToken)
    {
        var before = point.Tasks.ToDictionary(t => t.Id);
        var now = await master.GetTasksAsync(cancellationToken);
        foreach (var task in now.Where(t => !before.ContainsKey(t.Id)))
        {
            terminal.Write($"  Lost: {task.Title} ({task.Status})");
        }

        foreach (var task in now.Where(t => before.TryGetValue(t.Id, out var then) && then.UpdatedAt != t.UpdatedAt))
        {
            terminal.Write($"  As it was: {task.Title} (now {task.Status})");
        }

        foreach (var task in point.Tasks.Where(t => now.All(n => n.Id != t.Id)))
        {
            terminal.Write($"  Back again: {task.Title}");
        }

        if (await CatalogAsync(cancellationToken) != point.Catalog)
        {
            terminal.Write("  The catalog was changed since and goes back too.");
        }

        List<string> issues = [.. now.Where(t => !before.ContainsKey(t.Id)).Select(t => t.IssueUrl).OfType<string>()];
        if (issues.Count > 0)
        {
            terminal.Write("The forge does not go back. These issues are imported again, and worked on again, if they are open and assigned to the master's user; unassign them first to prevent that:");
            foreach (var issue in issues)
            {
                terminal.Write($"  {issue}");
            }
        }
    }

    /// <summary>Closes all workers, by the master where it answers, as it would start them again otherwise.</summary>
    /// <returns>Those the master ran.</returns>
    private async Task<List<string>> CloseAsync(RestorePoint point, CancellationToken cancellationToken)
    {
        var closed = new List<string>();
        if (await masterVersion(cancellationToken) is not null)
        {
            foreach (var tunnel in (await master.GetTunnelsAsync(cancellationToken)).Where(t => t.Runs))
            {
                terminal.Write($"Closing the worker '{tunnel.Name}'.");
                closed.Add(tunnel.Name);
                await master.ControlWorkerAsync(tunnel.Name, run: false, cancellationToken);
            }
        }

        foreach (var target in point.Workers.Select(w => w.Target).Concat(point.Rollback!.Added.Values))
        {
            await machines.StopAsync(target, cancellationToken);
        }

        return closed;
    }

    private RestorePoint Done(RestorePoint point, RollbackStep step)
    {
        point = point with { Rollback = point.Rollback! with { Step = step } };
        store.Write(point);
        return point;
    }

    /// <summary>Asks all machines, so that the person hears of every problem at once.</summary>
    private static async Task CheckAsync(IEnumerable<(string Name, string Target)> workers, Func<string, string, Task<string?>> check)
    {
        var problems = await Task.WhenAll(workers.Select(async w =>
        {
            try
            {
                return await check(w.Name, w.Target) is { } problem ? $"{w.Name}: {problem}" : null;
            }
            catch (CliException ex)
            {
                return $"{w.Name}: {ex.Message}";
            }
        }));
        Refuse([.. problems.OfType<string>()]);
    }

    private static void Refuse(List<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new CliException($"Nothing was changed, as all workers have to go along:\n  {string.Join("\n  ", problems)}");
        }
    }

    private async Task TryAsync(Func<Task> run, string otherwise)
    {
        try
        {
            await run();
        }
        catch (CliException ex)
        {
            terminal.Write($"{otherwise}: {ex.Message}");
        }
    }

    private async Task<string> CatalogAsync(CancellationToken cancellationToken) => JsonSerializer.Serialize(await catalog.GetCatalogAsync(cancellationToken));

    private static bool SamePath(string one, string other) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(one)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)), StringComparison.OrdinalIgnoreCase);

    private static string When(RestorePoint point) => point.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string Brief(string version) => version.Split('+')[0];
}
