using System.Text.RegularExpressions;
using AgentSwarm.Cli.Components;

namespace AgentSwarm.Cli;

/// <summary>What <c>worker add</c> was asked for.</summary>
internal sealed record AddWorker(
    string Target,
    string? Id = null,
    IReadOnlyList<string>? Repositories = null,
    IReadOnlyList<int>? Ports = null,
    bool Yes = false,
    IReadOnlyList<string>? Components = null,
    IReadOnlyList<string>? Workspaces = null);

/// <summary>The build of the worker that comes with this program, and the script that installs it.</summary>
internal sealed record WorkerPackage(string Script, string Source, string? Version)
{
    public static WorkerPackage Beside(string folder)
    {
        var source = Path.Combine(folder, "worker");
        var program = Path.Combine(source, "AgentSwarm.Worker.exe");
        return new WorkerPackage(
            Path.Combine(folder, "install-herdr-worker.ps1"),
            source,
            File.Exists(program) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(program).ProductVersion : null);
    }
}

/// <summary>
/// Adds, lists and removes workers on other machines. Every step of adding one looks first whether it is done already, so
/// the command can be run again after a failure.
/// </summary>
internal sealed partial class WorkerCommands(
    ITerminal terminal, IPrograms programs, IMaster master, Herdr herdr, WorkerPackage package, WorkerSetup setup, TimeSpan? patience = null)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly Ssh _ssh = new(programs);
    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(60);

    public async Task AddAsync(AddWorker request, CancellationToken cancellationToken)
    {
        var target = request.Target;
        if (target.StartsWith('-') || target.Contains(':', StringComparison.Ordinal))
        {
            throw new CliException($"'{target}' is not user@host or a Host of ~/.ssh/config; a port other than 22 goes there.");
        }

        // All that can refuse comes before anything is changed.
        var key = await master.GetKeyAsync(cancellationToken);
        var machine = await ConnectAsync(target, cancellationToken);
        if (machine.Administrator)
        {
            throw new CliException(
                $"{machine.User} is an administrator of {machine.ComputerName}. A worker runs any command its agent likes, so give it a user of "
                + "its own without administrator rights. Nothing was changed.");
        }

        if (machine.WorkerId is { } installed && request.Id is { } other && other != installed)
        {
            throw new CliException($"The worker on {target} is installed as '{installed}', not '{other}'.");
        }

        var id = machine.WorkerId ?? request.Id ?? NotInId().Replace(machine.ComputerName.ToLowerInvariant(), "-");
        var destination = await _ssh.ResolveAsync(target, cancellationToken);
        var hostKeys = await _ssh.KnownHostKeysAsync(destination, cancellationToken);
        terminal.Write($"Connected to {target}; the worker is '{id}'.");

        if (machine.WorkerId is null && terminal.Interactive)
        {
            var given = request.Repositories is { Count: > 0 } || request.Workspaces is { Count: > 0 };
            request = request with
            {
                Repositories = given ? request.Repositories : await setup.ChooseRepositoriesAsync([], cancellationToken),
                Workspaces = given ? request.Workspaces : await setup.ChooseWorkspacesAsync([], cancellationToken),
                Components = request.Components is { Count: > 0 } ? request.Components : await setup.ChooseComponentsAsync(cancellationToken),
            };
        }

        var herdrMachine = await AddToHerdrAsync(target, cancellationToken);
        await OpenTunnelAsync(id, target, destination, hostKeys, key, request.Ports, cancellationToken);
        var found = machine;
        machine = await InstallAsync(request, id, machine, cancellationToken);
        if (machine.NatsKey is { } natsKey)
        {
            await master.SetNatsKeyAsync(id, natsKey, cancellationToken);
            terminal.Write("NATS lets the worker in with its own key.");
        }
        else
        {
            terminal.Write($"The worker, {Brief(machine.WorkerVersion)}, has no key for NATS yet. Run this again once it is up to date: without one it is not let in where NATS asks for keys.");
        }

        var components = request.Components ?? [];

        // The installer has just shown it.
        if (machine == found && machine.WorkerKey is { } workerKey)
        {
            terminal.Write("The worker pushes with this key; the forge account it pushes as has to have it:");
            terminal.Write($"  {workerKey}");
        }

        await setup.DescribeAddedAsync(id, target, components, cancellationToken);
        if (components.Count > 0)
        {
            await setup.ApplyAsync(id, new ApplyOptions(request.Yes), cancellationToken);
        }

        await StartAsync(request, id, machine, herdrMachine, cancellationToken);
    }

    public async Task StartAsync(string name, CancellationToken cancellationToken)
    {
        await master.ControlWorkerAsync(name, run: true, cancellationToken);
        await WaitForWorkerAsync(name, "its machine", cancellationToken);
    }

    public async Task StopAsync(string name, CancellationToken cancellationToken)
    {
        await master.ControlWorkerAsync(name, run: false, cancellationToken);
        terminal.Write($"The worker '{name}' is closed and stays so until it is started again.");
    }

    public async Task ListAsync(CancellationToken cancellationToken)
    {
        var workers = (await master.GetWorkersAsync(cancellationToken)).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var tunnels = (await master.GetTunnelsAsync(cancellationToken)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var names = workers.Keys.Union(tunnels.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            terminal.Write("There are no workers.");
            return;
        }

        List<string[]> rows = [["WORKER", "STATE", "VERSION", "TUNNEL"]];
        foreach (var name in names)
        {
            var worker = workers.GetValueOrDefault(name);
            var tunnel = tunnels.GetValueOrDefault(name);
            rows.Add([
                name,
                worker is null ? "not registered" : worker.Online ? worker.State : "offline",
                worker?.Version?.Split('+')[0] ?? "-",
                tunnel is null ? "-" : $"{tunnel.State}, {tunnel.Target}{(tunnel.Error is null ? "" : $": {tunnel.Error}")}{(tunnel.WorkerProblem is null ? "" : $"; {tunnel.WorkerProblem}")}",
            ]);
        }

        var widths = Enumerable.Range(0, 3).Select(i => rows.Max(r => r[i].Length)).ToList();
        foreach (var row in rows)
        {
            terminal.Write(string.Join("  ", row.Select((cell, i) => i < widths.Count ? cell.PadRight(widths[i]) : cell)).TrimEnd());
        }
    }

    /// <summary>Closes a worker's tunnel and takes the master's key off its machine; the worker itself stays there.</summary>
    /// <param name="force">Go on where the machine cannot be reached and the key stays on it.</param>
    public async Task RemoveAsync(string name, bool yes, bool force, CancellationToken cancellationToken)
    {
        var tunnel = (await master.GetTunnelsAsync(cancellationToken)).FirstOrDefault(t => t.Name == name)
            ?? throw new CliException($"The master has no tunnel '{name}'.");
        if (!yes && !terminal.Confirm($"Close the tunnel to {name} ({tunnel.Target})? Its worker is cut off from the master."))
        {
            throw new CliException("Nothing was changed; --yes answers for you.");
        }

        var key = await master.GetKeyAsync(cancellationToken);
        var removed = await _ssh.TryRunAsync(tunnel.Target, RemoteScripts.RemoveKey(key), cancellationToken);
        if (removed.ExitCode != 0 && !force)
        {
            throw new CliException(
                $"The master's key could not be taken off {tunnel.Target}, so the tunnel stays: {Ssh.Told(removed)}\n"
                + "With --force the tunnel goes all the same, and the key stays in ~/.ssh/authorized_keys there.");
        }

        await master.RemoveTunnelAsync(name, cancellationToken);
        terminal.Write(removed.ExitCode == 0
            ? $"The tunnel to {name} is closed and the master's key is off {tunnel.Target}."
            : $"The tunnel to {name} is closed; the master's key is still in ~/.ssh/authorized_keys on {tunnel.Target}.");
        terminal.Write("The worker, its data and the machine in Herdr are left as they are.");
    }

    /// <summary>Reaches the machine, with the person's help where ssh needs it, and looks at it.</summary>
    private async Task<RemoteMachine> ConnectAsync(string target, CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await _ssh.TryRunAsync(target, RemoteScripts.Inspect, cancellationToken);
            if (result.ExitCode == 0)
            {
                return Ssh.ReadMachine(result.Output);
            }

            var told = Ssh.Told(result);

            // 255 is ssh's own; anything else comes from the machine.
            if (result.ExitCode != 255)
            {
                throw new CliException($"PowerShell 7 (pwsh) did not run on {target}; deploy/install-prerequisites.ps1 installs it there. It said: {told}");
            }

            if (terminal.Interactive && told.Contains("Host key verification failed", StringComparison.Ordinal)
                && !told.Contains("IDENTIFICATION HAS CHANGED", StringComparison.Ordinal))
            {
                terminal.Write($"This machine does not know {target} yet. Compare the fingerprint with the one there before you accept it.");

                // Only the question counts: without a key let in yet, the sign-in after it fails, which the next round finds.
                await programs.RunHereAsync(
                    "ssh", ["-o", "PreferredAuthentications=publickey", "-o", "StrictHostKeyChecking=ask", target, "exit"], cancellationToken);
                if ((await _ssh.TryRunAsync(target, "exit 0", cancellationToken)).Error.Contains("Host key verification failed", StringComparison.Ordinal))
                {
                    throw new CliException($"The host key of {target} was not accepted.");
                }

                continue;
            }

            if (told.Contains("Permission denied", StringComparison.Ordinal))
            {
                terminal.Write(KeyHelp(target));
                if (terminal.Interactive && terminal.Confirm("Try again?"))
                {
                    continue;
                }
            }

            throw new CliException($"ssh cannot connect to {target}: {told}");
        }
    }

    private static string KeyHelp(string target)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var key = Directory.Exists(folder) ? Directory.GetFiles(folder, "id_*.pub").Order(StringComparer.Ordinal).FirstOrDefault() : null;
        return key is null
            ? $"{target} lets you in with a key only, and you have none: make one with ssh-keygen, then run this again."
            : $"{target} does not let your key in. Add this line to .ssh\\authorized_keys in the home folder of that user there:\n  {File.ReadAllText(key).Trim()}";
    }

    private async Task<HerdrMachine> AddToHerdrAsync(string target, CancellationToken cancellationToken)
    {
        if (await herdr.FindAsync(target, cancellationToken) is { } known)
        {
            terminal.Write($"Herdr has the machine already, as {known.Name}.");
            return known;
        }

        terminal.Write("Adding the machine to Herdr...");
        await herdr.AddAsync(target, cancellationToken);
        return await herdr.FindAsync(target, cancellationToken) ?? throw new CliException($"Herdr added {target} but does not list it.");
    }

    private async Task OpenTunnelAsync(
        string id,
        string target,
        SshDestination destination,
        IReadOnlyList<string> hostKeys,
        string key,
        IReadOnlyList<int>? ports,
        CancellationToken cancellationToken)
    {
        await _ssh.RunAsync(target, RemoteScripts.AddKey(key), cancellationToken);
        var existing = (await master.GetTunnelsAsync(cancellationToken)).FirstOrDefault(t => t.Name == id);

        // Ports given once stay when the command is run again without them.
        await master.SaveTunnelAsync(
            id, destination.ToString(), hostKeys, ports is { Count: > 0 } ? ports : existing?.FurtherPorts ?? [], cancellationToken);

        terminal.Write("Waiting for the master's tunnel...");
        TunnelInfo? tunnel = null;
        if (!await WaitAsync(
            async () => (tunnel = (await master.GetTunnelsAsync(cancellationToken)).FirstOrDefault(t => t.Name == id))?.State == "Connected",
            cancellationToken))
        {
            var hint = tunnel?.Error?.Contains("forwarding failed", StringComparison.Ordinal) == true
                ? " Something there holds the port: a tunnel opened by hand, or a server of that machine's own."
                : "";
            throw new CliException(
                $"The tunnel did not come up: {tunnel?.Error ?? "no word from ssh"}.{hint} The master keeps trying; run this again to go on.");
        }

        terminal.Write(tunnel!.Ports.Count > 0 ? $"The tunnel is up, for ports {string.Join(", ", tunnel.Ports)}." : "It is the master's own machine and needs no tunnel.");
    }

    private async Task<RemoteMachine> InstallAsync(AddWorker request, string id, RemoteMachine machine, CancellationToken cancellationToken)
    {
        var repositories = request.Repositories ?? [];
        var workspaces = request.Workspaces ?? [];
        var further = repositories.Count + workspaces.Count > 0;
        var current = machine.WorkerVersion is not null && machine.WorkerVersion == package.Version;
        if (current && !further)
        {
            terminal.Write($"The worker is installed already, {Brief(machine.WorkerVersion)}.");
            return machine;
        }

        if (machine.WorkerRunning)
        {
            // Never closed from here: it may be in the middle of a task.
            var running = $"The worker is running, {Brief(machine.WorkerVersion)}, so it was not changed";
            var close = machine.Controlled ? $"Close it with 'agentswarm worker stop {id}'" : "Close it with Ctrl+C in its terminal";
            terminal.Write(current || (machine.Controlled && further)
                ? $"{running}. {close} and run this again to change its settings."
                : machine.Controlled
                ? $"The worker is running, {Brief(machine.WorkerVersion)}; the master brings it to its own version."
                : $"{running}. {close} and run this again to upgrade it to {Brief(package.Version)}.");
            return machine;
        }

        if (package.Version is null || !File.Exists(package.Script))
        {
            throw new CliException($"There is no worker to install in {package.Source}: build with deploy/publish.ps1.");
        }

        List<string> arguments = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", package.Script, "-Target", request.Target, "-Source", package.Source];
        if (machine.WorkerId is null)
        {
            arguments.AddRange(["-WorkerId", id]);
        }

        if (repositories.Count > 0)
        {
            arguments.AddRange(["-Repositories", string.Join(',', repositories)]);
        }

        if (workspaces.Count > 0)
        {
            arguments.AddRange(["-Workspaces", string.Join(',', workspaces)]);
        }

        // In this terminal, where the person sees how it goes.
        if (await programs.RunHereAsync("pwsh", arguments, cancellationToken) != 0)
        {
            throw new CliException("The worker could not be installed; run this again once the cause is gone.");
        }

        return Ssh.ReadMachine(await _ssh.RunAsync(request.Target, RemoteScripts.Inspect, cancellationToken));
    }

    private async Task StartAsync(AddWorker request, string id, RemoteMachine machine, HerdrMachine herdrMachine, CancellationToken cancellationToken)
    {
        if (!machine.WorkerRunning && !request.Yes && !terminal.Confirm($"Have the master start the worker, in a terminal of {herdrMachine.Name} in Herdr, and keep it running?"))
        {
            terminal.Write($"Have it started with: agentswarm worker start {id}");
            return;
        }

        // One that runs is taken over as it is, unless it is from before the master could start it.
        if (!machine.WorkerRunning || machine.Controlled)
        {
            await master.ControlWorkerAsync(id, run: true, cancellationToken);
        }

        await WaitForWorkerAsync(id, herdrMachine.Name, cancellationToken);
    }

    private async Task WaitForWorkerAsync(string id, string machine, CancellationToken cancellationToken)
    {
        terminal.Write("Waiting for the worker to register...");
        if (!await WaitAsync(
            async () => (await master.GetWorkersAsync(cancellationToken)).Any(w => w.Id == id && w.Online), cancellationToken))
        {
            throw new CliException($"The worker '{id}' has not registered with the master; its terminal on {machine} in Herdr says why.");
        }

        terminal.Write($"The worker '{id}' is online.");
    }

    private async Task<bool> WaitAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _patience;
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(PollInterval < _patience ? PollInterval : _patience, cancellationToken);
        }

        return true;
    }

    private static string Brief(string? version) => version?.Split('+')[0] ?? "of an unknown version";

    [GeneratedRegex("[^a-z0-9_-]")]
    private static partial Regex NotInId();
}
