using System.CommandLine;
using AgentSwarm.Cli;
using AgentSwarm.Cli.Components;

var masterOption = new Option<Uri>("--master")
{
    Description = "Address of the master.",
    DefaultValueFactory = _ => new Uri("http://localhost:5080/"),
    Recursive = true,
};
var natsOption = new Option<Uri>("--nats")
{
    Description = "Address of the master's NATS server, where components are published.",
    DefaultValueFactory = _ => new Uri("nats://localhost:4222"),
    Recursive = true,
};
var yesOption = new Option<bool>("--yes", "-y") { Description = "Answer yes to questions that need only a yes." };

var target = new Argument<string>("target") { Description = "The worker's machine and user, as ssh takes it: user@host, or a Host of ~/.ssh/config." };
var id = new Option<string?>("--id") { Description = "The worker's id on its first installation; by default the computer's name." };
var repositories = new Option<string[]>("--repository", "-r") { Description = "A repository of the master's catalog it is to serve; may be repeated." };
var agents = new Option<string[]>("--agent") { Description = "An agent to set up on it: claude or qwen; may be repeated." };
var ports = new Option<int[]>("--port") { Description = "A further port of this machine's localhost its machine is to reach; may be repeated." };
var docker = new Option<bool>("--docker") { Description = "Set up Docker for its sessions, in WSL." };
var add = new Command("add", "Set up a worker on a machine: Herdr, the master's way there and the worker itself. Safe to run again.")
{
    target, id, repositories, agents, ports, docker, yesOption,
};
add.SetAction((parsed, ct) => RunAsync(
    parsed,
    commands => commands.AddAsync(
        new AddWorker(
            parsed.GetValue(target)!,
            parsed.GetValue(id),
            parsed.GetValue(repositories),
            parsed.GetValue(agents),
            parsed.GetValue(ports),
            parsed.GetValue(docker),
            parsed.GetValue(yesOption)),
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

var start = new Command("start", "Have the master start a worker, and start it again whenever it goes down.") { name };
start.SetAction((parsed, ct) => RunAsync(parsed, commands => commands.StartAsync(parsed.GetValue(name)!, ct)));
var stop = new Command("stop", "Have the master close a worker and leave it so. A task it was running goes on when it starts again.") { name };
stop.SetAction((parsed, ct) => RunAsync(parsed, commands => commands.StopAsync(parsed.GetValue(name)!, ct)));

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

var root = new RootCommand("Sets up AgentSwarm's workers. Run it as the user whose Herdr shows them.")
{
    new Command("worker", "Workers and their machines.") { add, list, start, stop, remove },
    new Command("components", "What workers can be equipped with, such as agents and Docker.") { publish, published, trust },
};
root.Options.Add(masterOption);
root.Options.Add(natsOption);
return await root.Parse(args).InvokeAsync();

async Task<int> RunAsync(ParseResult parsed, Func<WorkerCommands, Task> run)
{
    var programs = new SystemPrograms();
    using var master = new MasterClient(parsed.GetValue(masterOption)!);
    return await GuardAsync(() => run(new WorkerCommands(
        new SystemTerminal(), programs, master, new Herdr(programs, Herdr.DefaultCommand()), WorkerPackage.Beside(AppContext.BaseDirectory))));
}

async Task<int> RunComponentsAsync(ParseResult parsed, Func<ComponentCommands, Task> run)
{
    await using var store = new NatsComponentStore(parsed.GetValue(natsOption)!);
    var keys = new ComponentKeys(UserFolder());
    return await GuardAsync(() => run(new ComponentCommands(new SystemTerminal(), new ComponentLibrary(store, keys), keys, TimeProvider.System)));
}

static string UserFolder() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentswarm");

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
