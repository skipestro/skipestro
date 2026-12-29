using System.CommandLine;
using Skipestro.Cli;
using Skipestro.Cli.Catalog;
using Skipestro.Cli.Components;
using Skipestro.Cli.Masters;
using Skipestro.Cli.RestorePoints;
using Skipestro.Cli.Upgrades;
using Skipestro.Contracts;
using Skipestro.Messaging;
using Skipestro.Messaging.Releases;

var masterOption = new Option<Uri>("--master")
{
    Description = "Address of the master.",
    DefaultValueFactory = _ => new Uri("http://localhost:5080/"),
    CustomParser = CatalogCommandLine.Address,
    Recursive = true,
};
var keyOption = new Option<string>("--key-file")
{
    Description = "The file with the key of the master's API.",
    DefaultValueFactory = _ => ApiKeyFile.InstalledPath,
    Recursive = true,
};
var natsOption = new Option<Uri>("--nats")
{
    Description = "Address of the master's NATS server, where components are published.",
    DefaultValueFactory = _ => new Uri("nats://localhost:4222"),
    CustomParser = CatalogCommandLine.Address,
    Recursive = true,
};
var natsKeyOption = new Option<string>("--nats-key-file")
{
    Description = "The file with the key for that server.",
    DefaultValueFactory = _ => ApiKeyFile.InstalledNatsKeyPath,
    Recursive = true,
};
var yesOption = new Option<bool>("--yes", "-y") { Description = "Answer yes to questions that need only a yes." };

var target = new Argument<string>("target") { Description = "The worker's machine and user, as ssh takes it: user@host, or a Host of ~/.ssh/config." };
var id = new Option<string?>("--id") { Description = "The worker's id on its first installation; by default the computer's name." };
var repositories = new Option<string[]>("--repository", "-r") { Description = "A repository of the master's catalog to limit it to, alone; may be repeated. Without any it takes tasks on all." };
var workspaces = new Option<string[]>("--workspace", "-w") { Description = "A workspace of the master's catalog to limit it to; may be repeated." };
var ports = new Option<int[]>("--port") { Description = "A further port of this machine's localhost its machine is to reach; may be repeated." };
var components = new Option<string[]>("--component") { Description = "A published component to equip it with, such as an agent or a tool; may be repeated." };
var autostart = new Option<bool>("--autostart") { Description = "Have the master start the worker now and keep it running, also after a crash or a restart of its machine." };
var add = new Command("add", "Set up a worker on a machine: Herdr, the master's way there and the worker itself. Safe to run again.")
{
    target, id, repositories, workspaces, components, ports, autostart, yesOption,
};
add.SetAction((parsed, ct) => RunAsync(
    parsed,
    commands => commands.AddAsync(
        new AddWorker(
            parsed.GetValue(target)!,
            parsed.GetValue(id),
            parsed.GetValue(repositories),
            parsed.GetValue(ports),
            parsed.GetValue(yesOption),
            parsed.GetValue(components),
            parsed.GetValue(workspaces),
            parsed.GetValue(autostart)),
        ct)));

var list = new Command("list", "List the workers and the master's tunnels to their machines.");
list.SetAction((parsed, ct) => RunAsync(parsed, commands => commands.ListAsync(ct)));

var name = new Argument<string>("name") { Description = "The worker's id, as worker list shows it." };
var force = new Option<bool>("--force") { Description = "Remove the tunnel even if its machine cannot be reached; the master's key then stays there." };
var remove = new Command("remove", "Close the tunnel to a worker's machine and take the master's key off it. The worker stays installed.")
{
    name, force, yesOption,
};
remove.SetAction((parsed, ct) => RunAsync(
    parsed, commands => commands.RemoveAsync(parsed.GetValue(name)!, parsed.GetValue(yesOption), parsed.GetValue(force), ct)));

var start = new Command("start", "Have the master start a worker and keep it running until worker stop.") { name };
start.SetAction((parsed, ct) => RunAsync(parsed, commands => commands.StartAsync(parsed.GetValue(name)!, ct)));
var stop = new Command("stop", "Have the master close a worker and leave it so. A task it was running goes on when it starts again.") { name };
stop.SetAction((parsed, ct) => RunAsync(parsed, commands => commands.StopAsync(parsed.GetValue(name)!, ct)));

var plan = new Command("plan", "Show what differs between a worker and its description, ~/.skipestro/workers/<id>.json.") { name };
plan.SetAction((parsed, ct) => RunSetupAsync(parsed, setup => setup.PlanAsync(parsed.GetValue(name)!, ct)));
var now = new Option<bool>("--now") { Description = "Do not wait for the worker's task to end: it goes on afterwards." };
var purge = new Option<bool>("--purge") { Description = "Have components that are removed take their data with them." };
var renew = new Option<string[]>("--renew-secrets") { Description = "A component whose secrets are to be asked for again; may be repeated." };
var apply = new Command("apply", "Bring a worker to its description: install, change and remove components, repositories and workspaces.") { name, now, purge, renew, yesOption };
apply.SetAction((parsed, ct) => RunSetupAsync(parsed, setup => setup.ApplyAsync(
    parsed.GetValue(name)!, new ApplyOptions(parsed.GetValue(yesOption), parsed.GetValue(now), parsed.GetValue(purge), parsed.GetValue(renew)), ct)));
var edit = new Command("edit", "Choose a worker's repositories, workspaces and components from lists, and bring it to that.") { name, now, purge, yesOption };
edit.SetAction((parsed, ct) => RunSetupAsync(parsed, setup => setup.EditAsync(
    parsed.GetValue(name)!, new ApplyOptions(parsed.GetValue(yesOption), parsed.GetValue(now), parsed.GetValue(purge)), ct)));
var replace = new Option<bool>("--force") { Description = "Replace the description there is." };
var export = new Command("export", "Write the description of a worker from what it is now.") { name, replace };
export.SetAction((parsed, ct) => RunSetupAsync(parsed, setup => setup.ExportAsync(parsed.GetValue(name)!, parsed.GetValue(replace), ct)));

var folder = new Argument<string>("folder") { Description = "The folder with the components, each a folder with a component.json." };
var publish = new Command("publish", "Sign the components in a folder and put them in place of all that are published.") { folder, yesOption };
publish.SetAction((parsed, ct) => RunComponentsAsync(
    parsed, commands => commands.PublishAsync(parsed.GetValue(folder)!, parsed.GetValue(yesOption), ct)));
var published = new Command("list", "List the published components with their parameters.");
published.SetAction((parsed, ct) => RunComponentsAsync(parsed, commands => commands.ListAsync(ct)));
var keyFile = new Argument<string>("file") { Description = "The public key, as PEM." };
var trust = new Command("trust", "Trust components somebody else signed: they run programs on your workers.") { keyFile };
trust.SetAction((parsed, ct) => RunComponentsAsync(parsed, commands =>
{
    commands.Trust(parsed.GetValue(keyFile)!);
    return Task.CompletedTask;
}));

var component = new Argument<string>("component") { Description = "The component's name." };
var administrator = new Option<string>("--target") { Description = "The machine, with a user who is an administrator there: admin@host.", Required = true };
var forWorker = new Option<string?>("--worker") { Description = "The worker whose description has the component's parameters." };
var prepare = new Command("prepare", "Do an administrator's part of installing a component on a machine.") { component, administrator, forWorker };
prepare.SetAction((parsed, ct) => RunComponentsAsync(parsed, commands => commands.PrepareAsync(
    parsed.GetValue(component)!, parsed.GetValue(administrator)!, parsed.GetValue(forWorker), ct)));

var appHome = new Option<string>("--app-home")
{
    Description = $"The Herdr app's folder; by default {DashboardInstaller.HomeVariable} or ~/.config/herdr-app.",
    DefaultValueFactory = _ => DashboardInstaller.DefaultHome(),
};
var install = new Command("install", "Put the panel of projects, the workers and the dashboard into your Herdr app, or update them. Safe to run again.") { appHome };
install.SetAction((parsed, ct) => GuardAsync(() =>
{
    var home = Path.GetFullPath(parsed.GetValue(appHome)!);
    // The app's command asks the window of that folder.
    Environment.SetEnvironmentVariable(DashboardInstaller.HomeVariable, home);
    return new DashboardInstaller(new SystemTerminal(), new SystemPrograms(), DashboardInstaller.DefaultCommand(), home).InstallAsync(ct);
}));

var source = new Option<string?>("--source")
{
    Description = "The name of a source of releases, or an address or folder with them; by default the source in use.",
};
var sourceName = new Argument<string>("name") { Description = "The source's name." };
var sourceLocation = new Argument<string>("location") { Description = "A repository on GitHub, or a folder or address with a release." };
var preReleases = new Option<bool>("--prereleases") { Description = "Take the pre-releases on GitHub too, which every commit on master gets." };
var listSources = new Command("list", "List the sources; a * marks the one in use.");
listSources.SetAction((parsed, _) => RunSourcesAsync(parsed, sources =>
{
    sources.List();
    return Task.CompletedTask;
}));
var addSource = new Command("add", "Add a source. The first one is used at once.") { sourceName, sourceLocation, preReleases };
addSource.SetAction((parsed, ct) => RunSourcesAsync(parsed, sources =>
    sources.AddAsync(parsed.GetValue(sourceName)!, parsed.GetValue(sourceLocation)!, ct, parsed.GetValue(preReleases))));
var useSource = new Command("use", "Take new versions from this source.") { sourceName };
useSource.SetAction((parsed, ct) => RunSourcesAsync(parsed, sources => sources.UseAsync(parsed.GetValue(sourceName)!, ct)));
var removeSource = new Command("remove", "Forget a source.") { sourceName };
removeSource.SetAction((parsed, ct) => RunSourcesAsync(parsed, sources => sources.RemoveAsync(parsed.GetValue(sourceName)!, ct)));
var versions = new Command("versions", "Show the installed versions and those there are to upgrade to.") { source, appHome };
versions.SetAction((parsed, ct) => RunUpgradeAsync(parsed, async upgrades =>
{
    await upgrades.ListAsync(parsed.GetValue(source), ct);
    return 0;
}));
var version = new Argument<string?>("version") { Description = "The version to go to; by default the latest.", Arity = ArgumentArity.ZeroOrOne };
var restorePoint = new Option<bool>("--restore-point")
{
    Description = "First keep the whole swarm as it is, databases and programs, so that skipestro rollback can go back to it.",
};
var upgrade = new Command("upgrade", "Bring this command, and the master and the dashboard if they are installed, to another version. Safe to run again.")
{
    version, source, appHome, restorePoint, yesOption,
};
upgrade.SetAction((parsed, ct) => RunUpgradeAsync(parsed, upgrades => upgrades.UpgradeAsync(
    parsed.GetValue(version),
    parsed.GetValue(source),
    Further(parsed),
    ct,
    parsed.GetValue(restorePoint),
    parsed.GetValue(yesOption))));
var rollback = new Command("rollback", "Bring the master, its workers, this command and the dashboard back to the restore point. Safe to run again.") { appHome, yesOption };
rollback.SetAction((parsed, ct) => RunRestorePointAsync(parsed, points => points.RollbackAsync(parsed.GetValue(yesOption), Further(parsed), ct)));
var showPoint = new Command("show", "Show the restore point there is.");
showPoint.SetAction((parsed, _) => RunRestorePointAsync(parsed, points =>
{
    points.Show();
    return Task.FromResult(0);
}));
var removePoint = new Command("remove", "Remove the restore point from all machines.") { yesOption };
removePoint.SetAction((parsed, ct) => RunRestorePointAsync(parsed, async points =>
{
    await points.RemoveAsync(parsed.GetValue(yesOption), ct);
    return 0;
}));
var to = new Option<string>("--to") { Description = "The folder to install into.", Required = true };
// For deploy/install-cli.ps1, which sees to the PATH.
var installSelf = new Command("install", "Copy this command to where it is to stay.") { to, source };
installSelf.Hidden = true;
installSelf.SetAction((parsed, _) => RunUpgradeAsync(parsed, upgrades =>
{
    upgrades.Install(parsed.GetValue(to)!, parsed.GetValue(source));
    return Task.FromResult(0);
}));

var user = new Option<string?>("--user") { Description = "Who may use the master, besides those let in before; by default you." };
var installMaster = new Command("install", "Install the master and NATS on this machine as services, or repair them, at the version of this command.") { source, user };
installMaster.SetAction((parsed, ct) => RunUpgradeAsync(parsed, async upgrades =>
{
    await upgrades.InstallMasterAsync(parsed.GetValue(source), parsed.GetValue(user), ct);
    return 0;
}));
var removeData = new Option<bool>("--remove-data") { Description = "Remove the database and the settings too." };
var uninstallMaster = new Command("uninstall", "Remove the master and NATS from this machine.") { removeData, yesOption };
uninstallMaster.SetAction((parsed, ct) => GuardAsync(() => Master().UninstallAsync(parsed.GetValue(removeData), parsed.GetValue(yesOption), ct)));

// The administrator's side of these and of restore points, which they start themselves.
var pipe = new Option<string>(Elevation.PipeOption) { Required = true };
var versionToInstall = new Option<string>("--version-to-install") { Required = true };
var installElevated = new Command(MasterCommands.InstallCommand) { versionToInstall, source, user, pipe };
installElevated.Hidden = true;
installElevated.SetAction((parsed, _) => RunElevatedAsync(parsed, (installation, http) => installation.InstallAsync(
    parsed.GetValue(versionToInstall)!, new ReleaseSource(parsed.GetValue(source)!, http), parsed.GetValue(user)!)));
var uninstallElevated = new Command(MasterCommands.UninstallCommand) { removeData, pipe };
uninstallElevated.Hidden = true;
uninstallElevated.SetAction((parsed, _) => RunElevatedAsync(parsed, (installation, _) => installation.UninstallAsync(parsed.GetValue(removeData))));

var point = new Option<string>("--point") { Required = true };
var rollbackId = new Option<string>("--rollback") { Required = true };
var savePointElevated = new Command(MasterCommands.SavePointCommand) { point, pipe };
savePointElevated.Hidden = true;
savePointElevated.SetAction((parsed, _) => RunRestoreElevatedAsync(parsed, restore => restore.SaveAsync(parsed.GetValue(point)!)));
var restorePointElevated = new Command(MasterCommands.RestorePointCommand) { point, rollbackId, user, pipe };
restorePointElevated.Hidden = true;
restorePointElevated.SetAction((parsed, _) => RunRestoreElevatedAsync(
    parsed, restore => restore.RestoreAsync(parsed.GetValue(point)!, parsed.GetValue(rollbackId)!, parsed.GetValue(user)!)));
var removePointsElevated = new Command(MasterCommands.RemovePointsCommand) { pipe };
removePointsElevated.Hidden = true;
removePointsElevated.SetAction((parsed, _) => RunRestoreElevatedAsync(parsed, restore =>
{
    restore.Remove();
    return Task.CompletedTask;
}));

var root = new RootCommand("Sets up Skipestro: the master, its catalog, its workers and its dashboard. Run it as the user whose Herdr shows them.")
{
    new Command("worker", "Workers and their machines.") { add, list, edit, plan, apply, export, start, stop, remove },
    new Command("components", "What workers can be equipped with, such as agents and Docker.") { publish, published, prepare, trust },
    new Command("dashboard", "Skipestro in your Herdr app.") { install },
    new Command("master", "The master on this machine.")
    {
        installMaster, uninstallMaster, installElevated, uninstallElevated, savePointElevated, restorePointElevated, removePointsElevated,
    },
    new Command("source", "Where new versions come from.") { listSources, addSource, useSource, removeSource },
    versions,
    upgrade,
    rollback,
    new Command("restore-point", "The state of the whole swarm that skipestro upgrade --restore-point kept.") { showPoint, removePoint },
    installSelf,
};
foreach (var command in CatalogCommandLine.Create(RunCatalogAsync))
{
    root.Subcommands.Add(command);
}

var headers = new Command("mcp-headers", "Print the headers an MCP client needs for the master, with its key: the headersHelper of Claude Code.");
headers.SetAction((parsed, _) => GuardAsync(() =>
{
    Console.WriteLine(new MasterKey(parsed.GetValue(keyOption)!).Headers());
    return Task.CompletedTask;
}));
root.Subcommands.Add(headers);

root.Options.Add(masterOption);
root.Options.Add(keyOption);
root.Options.Add(natsOption);
root.Options.Add(natsKeyOption);
return await root.Parse(args).InvokeAsync();

Task<int> RunAsync(ParseResult parsed, Func<WorkerCommands, Task> run) => ConnectAsync(parsed, (master, setup) =>
{
    var programs = new SystemPrograms();
    return run(new WorkerCommands(
        new SystemTerminal(), programs, master, new Herdr(programs, Herdr.DefaultCommand()), WorkerPackage.Beside(AppContext.BaseDirectory), setup));
});

Task<int> RunSetupAsync(ParseResult parsed, Func<WorkerSetup, Task> run) => ConnectAsync(parsed, (_, setup) => run(setup));

async Task<int> RunSourcesAsync(ParseResult parsed, Func<SourceCommands, Task> run)
{
    using var master = new MasterClient(parsed.GetValue(masterOption)!, new MasterKey(parsed.GetValue(keyOption)!));
    using var http = new HttpClient();
    var (terminal, settings) = (new SystemTerminal(), new CliSettings(UserFolder()));
    var source = new MasterSource(terminal, settings, http, master.GetVersionAsync, master.SetReleaseSourceAsync);
    return await GuardAsync(() => run(new SourceCommands(terminal, settings, ReleaseTrust.BuiltIn, http, source)));
}

Task<int> RunUpgradeAsync(ParseResult parsed, Func<UpgradeCommands, Task<int>> run) => RunVersionsAsync(parsed, (upgrades, _) => run(upgrades));

Task<int> RunRestorePointAsync(ParseResult parsed, Func<RestorePointCommands, Task<int>> run) => RunVersionsAsync(parsed, (_, points) => run(points));

// For another version of this command, which goes on with what this one began.
string[] Further(ParseResult parsed) =>
[
    "--app-home", Path.GetFullPath(parsed.GetValue(appHome)!), "--master", parsed.GetValue(masterOption)!.ToString(), "--key-file", parsed.GetValue(keyOption)!,
];

async Task<int> RunVersionsAsync(ParseResult parsed, Func<UpgradeCommands, RestorePointCommands, Task<int>> run)
{
    using var master = new MasterClient(parsed.GetValue(masterOption)!, new MasterKey(parsed.GetValue(keyOption)!));
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    var home = Path.GetFullPath(parsed.GetValue(appHome) ?? DashboardInstaller.DefaultHome());
    Environment.SetEnvironmentVariable(DashboardInstaller.HomeVariable, home);
    var (terminal, programs) = (new SystemTerminal(), new SystemPrograms());
    var exitCode = 0;
    var command = new InstalledCommand(AppContext.BaseDirectory, NodeVersion.Current);
    var dashboard = new DashboardInstaller(terminal, programs, DashboardInstaller.DefaultCommand(), home);
    var points = new RestorePointCommands(
        terminal,
        programs,
        command,
        new RestorePointStore(Path.Combine(UserFolder(), "restore-point")),
        master,
        master,
        Master(),
        new WorkerRestore(programs, terminal),
        dashboard,
        master.GetVersionAsync,
        TimeProvider.System);
    var settings = new CliSettings(UserFolder());
    var masterSource = new MasterSource(terminal, settings, http, master.GetVersionAsync, master.SetReleaseSourceAsync);
    var upgrades = new UpgradeCommands(
        terminal, programs, command, settings, ReleaseTrust.BuiltIn, http, master.GetVersionAsync, Master(), dashboard, points, masterSource);
    var failed = await GuardAsync(async () => exitCode = await run(upgrades, points));
    return failed != 0 ? failed : exitCode;
}

async Task<int> RunCatalogAsync(ParseResult parsed, Func<CatalogCommands, Task> run)
{
    using var master = new MasterClient(parsed.GetValue(masterOption)!, new MasterKey(parsed.GetValue(keyOption)!));
    return await GuardAsync(() => run(new CatalogCommands(new SystemTerminal(), master, new RepositoryReach(new SystemPrograms(), master))));
}

async Task<int> ConnectAsync(ParseResult parsed, Func<MasterClient, WorkerSetup, Task> run)
{
    using var master = new MasterClient(parsed.GetValue(masterOption)!, new MasterKey(parsed.GetValue(keyOption)!));
    await using var store = new NatsComponentStore(parsed.GetValue(natsOption)!, parsed.GetValue(natsKeyOption)!);
    var terminal = new SystemTerminal();
    return await GuardAsync(() => run(master, new WorkerSetup(
        terminal,
        new WorkerMachine(new SystemPrograms(), terminal),
        master,
        new ComponentLibrary(store, new ComponentKeys(UserFolder())),
        new WorkerDescriptions(UserFolder()))));
}

async Task<int> RunComponentsAsync(ParseResult parsed, Func<ComponentCommands, Task> run)
{
    await using var store = new NatsComponentStore(parsed.GetValue(natsOption)!, parsed.GetValue(natsKeyOption)!);
    var keys = new ComponentKeys(UserFolder());
    var terminal = new SystemTerminal();
    return await GuardAsync(() => run(new ComponentCommands(
        terminal,
        new ComponentLibrary(store, keys),
        keys,
        new WorkerDescriptions(UserFolder()),
        new WorkerMachine(new SystemPrograms(), terminal),
        TimeProvider.System)));
}

static MasterCommands Master() => new(
    new SystemTerminal(), new Elevation(Environment.ProcessPath!), MasterPlace.Default, NodeVersion.Current, $"{Environment.UserDomainName}\\{Environment.UserName}");

Task<int> RunElevatedAsync(ParseResult parsed, Func<MasterInstallation, HttpClient, Task> run) =>
    AnswerAsync(parsed, async (service, script, report) =>
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        await run(new MasterInstallation(MasterPlace.Default, ReleaseTrust.BuiltIn, service, script, report), http);
    });

Task<int> RunRestoreElevatedAsync(ParseResult parsed, Func<MasterRestore, Task> run) =>
    AnswerAsync(parsed, (service, script, report) => run(
        new MasterRestore(MasterPlace.Default, service, script, (url, keyPath) => new SwarmMessages(url, keyPath), report)));

Task<int> AnswerAsync(ParseResult parsed, Func<IMasterService, IInstallScript, Action<string>, Task> run) =>
    Elevation.AnswerAsync(parsed.GetValue(pipe)!, async report =>
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            throw new CliException("This takes an administrator's rights on Windows.");
        }

        await run(new WindowsMasterService(), new InstallScript(new SystemPrograms()), report);
    });

static string UserFolder() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".skipestro");

static async Task<int> GuardAsync(Func<Task> run)
{
    try
    {
        await run();
        return 0;
    }
    catch (CliException ex)
    {
        await Console.Error.WriteLineAsync(ex.Message);
        return 1;
    }
    catch (OperationCanceledException)
    {
        await Console.Error.WriteLineAsync("Cancelled. Run the command again to go on.");
        return 1;
    }
}
