using Skipestro.Cli.Components;

namespace Skipestro.Cli.Tests;

public sealed class WorkerCommandsTests : IDisposable
{
    private const string Tunnel = "tunnel laptop-7 agent@192.168.1.7:2200 [ssh-ed25519 AAAAhost] []";

    private readonly FakeMachine _machine = new();
    private readonly FakeTerminal _terminal = new();
    private readonly FakeMaster _master;
    private readonly WorkerCommands _commands;
    private readonly WorkerDescriptions _descriptions;
    private readonly ComponentLibrary _library;
    private readonly string _folder = Directory.CreateTempSubdirectory("cli-tests").FullName;

    public WorkerCommandsTests()
    {
        _master = new FakeMaster(_machine);
        var script = Path.Combine(_folder, "install-herdr-worker.ps1");
        File.WriteAllText(script, "");
        _library = new ComponentLibrary(new MemoryStore(), new ComponentKeys(_folder));
        var setup = new WorkerSetup(_terminal, new WorkerMachine(_machine, _terminal), _master, _library, _descriptions = new WorkerDescriptions(_folder));
        _commands = new WorkerCommands(
            _terminal, _machine, _master, new Herdr(_machine, "hc"), new WorkerPackage(script, _folder, "1.2.0+abc"), setup, TimeSpan.FromMilliseconds(20));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task New_worker_is_set_up_from_herdr_to_the_running_worker()
    {
        await _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app", "docs"], Autostart: true), Ct);

        Assert.Equal(
            [
                "add to herdr",
                "let the key in",
                Tunnel,
                "install -Target agent@laptop -Source -WorkerId laptop-7 -Repositories app,docs",
                "let laptop-7 into NATS with UWORKER",
                "start laptop-7",
            ],
            _machine.Steps);
        Assert.Equal("laptop-7 is online.", _terminal.Lines[^1]);
        var description = _descriptions.Read("laptop-7");
        Assert.Equal(("agent@laptop", "app"), (description.Target, Assert.Single(description.Repositories)));
    }

    [Fact]
    public async Task Another_address_of_a_worker_goes_into_its_description_which_stays_otherwise()
    {
        _descriptions.Save("laptop-7", new WorkerDescription("agent@192.168.1.7", ["docs"], ["shop"], new Dictionary<string, IReadOnlyDictionary<string, string>>()));

        await _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"]), Ct);

        var description = _descriptions.Read("laptop-7");
        Assert.Equal(("agent@laptop", "docs", "shop"), (description.Target, Assert.Single(description.Repositories), Assert.Single(description.Workspaces)));
        Assert.Contains(_terminal.Lines, l => l.Contains("agent@192.168.1.7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_to_take_tasks_on_is_asked_for_when_not_given()
    {
        _terminal.Chosen["Repositories"] = ["app", "docs"];
        _terminal.Chosen["Workspaces"] = ["shop"];

        await _commands.AddAsync(new AddWorker("agent@laptop"), Ct);

        Assert.Equal([[new Choice("app"), new Choice("docs")], [new Choice("shop")]], _terminal.Lists);
        Assert.Contains(_terminal.Lines, l => l.StartsWith("No components are published", StringComparison.Ordinal));
        Assert.Contains("install -Target agent@laptop -Source -WorkerId laptop-7 -Repositories app,docs -Workspaces shop", _machine.Steps);
    }

    [Fact]
    public async Task Components_of_a_new_worker_are_chosen_and_kept_when_they_cannot_be_installed_yet()
    {
        var source = Path.Combine(_folder, "source");
        foreach (var name in (string[])["claude", "docker"])
        {
            Directory.CreateDirectory(Path.Combine(source, name));
            await File.WriteAllTextAsync(Path.Combine(source, name, "install.ps1"), "", Ct);
            await File.WriteAllTextAsync(
                Path.Combine(source, name, "component.json"),
                $$$"""{ "description": "About {{{name}}}", "parameters": { "size": { "description": "Its size" } } }""",
                Ct);
        }

        await _library.PublishAsync(ComponentPackage.ReadAll(source), DateTimeOffset.UtcNow, _ => { }, Ct);
        _terminal.Chosen["Components"] = ["claude", "docker"];

        var failed = await Assert.ThrowsAsync<CliException>(() => _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"]), Ct));

        Assert.Contains("needs 'size'", failed.Message, StringComparison.Ordinal);
        Assert.Equal([new Choice("claude", "About claude"), new Choice("docker", "About docker")], Assert.Single(_terminal.Lists));
        Assert.Equal(["claude", "docker"], _descriptions.Read("laptop-7").Components.Keys);
    }

    [Fact]
    public async Task Run_again_it_does_only_what_is_missing()
    {
        _machine.InstallerFailure = "no claude.exe";
        await Assert.ThrowsAsync<CliException>(() => _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"], Ports: [5555]), Ct));
        Assert.DoesNotContain("start laptop-7", _machine.Steps);
        _machine.InstallerFailure = null;
        _machine.Steps.Clear();

        await _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"], Autostart: true), Ct);

        // The key and the tunnel are given again, which changes nothing; the port given before stays.
        Assert.Equal(
            ["let the key in", Tunnel.Replace("[]", "[5555]", StringComparison.Ordinal), "install -Target agent@laptop -Source -WorkerId laptop-7 -Repositories app", "let laptop-7 into NATS with UWORKER", "start laptop-7"],
            _machine.Steps);

        // The worker that runs is only handed to the master.
        _machine.Steps.Clear();
        await _commands.AddAsync(new AddWorker("agent@laptop"), Ct);
        Assert.Equal(4, _machine.Steps.Count);
        Assert.Equal("start laptop-7", _machine.Steps[^1]);
        Assert.Contains(_terminal.Lines, l => l.Contains("ssh-ed25519 AAAAworker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Worker_from_before_it_had_a_key_for_NATS_is_told_of()
    {
        _machine.NatsKey = null;

        await _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"]), Ct);

        Assert.DoesNotContain(_machine.Steps, s => s.Contains("NATS", StringComparison.Ordinal));
        Assert.Contains(_terminal.Lines, l => l.Contains("has no key for NATS yet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Administrator_is_refused_before_anything_is_changed()
    {
        _machine.Administrator = true;

        var refused = await Assert.ThrowsAsync<CliException>(() => _commands.AddAsync(new AddWorker("agent@laptop"), Ct));

        Assert.Contains("administrator", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_machine.Steps);
        Assert.Empty(_master.Tunnels);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("agent@laptop:2200")]
    public async Task Target_ssh_would_take_for_something_else_is_refused(string target)
    {
        await Assert.ThrowsAsync<CliException>(() => _commands.AddAsync(new AddWorker(target), Ct));

        Assert.Empty(_machine.Steps);
    }

    [Fact]
    public async Task Tunnel_that_does_not_come_up_stops_before_the_worker()
    {
        _master.TunnelError = "Error: remote port forwarding failed for listen port 4222";

        var failed = await Assert.ThrowsAsync<CliException>(() => _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"]), Ct));

        Assert.Contains("listen port 4222", failed.Message, StringComparison.Ordinal);
        Assert.Contains("a tunnel opened by hand", failed.Message, StringComparison.Ordinal);
        Assert.Equal(Tunnel, _machine.Steps[^1]);
    }

    [Fact]
    public async Task Running_worker_of_another_version_is_not_touched()
    {
        (_machine.InHerdr, _machine.Installed, _machine.Running, _machine.Version, _machine.Controlled) = (true, true, true, "1.1.0+old", false);

        await _commands.AddAsync(new AddWorker("agent@laptop"), Ct);

        Assert.Equal(["let the key in", Tunnel, "let laptop-7 into NATS with UWORKER"], _machine.Steps);
        Assert.Contains(_terminal.Lines, l => l.Contains("Ctrl+C", StringComparison.Ordinal) && l.Contains("upgrade it to 1.2.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Worker_is_stopped_and_started_through_the_master()
    {
        (_machine.Installed, _machine.Running) = (true, true);

        await _commands.StopAsync("laptop-7", Ct);
        Assert.False(_machine.Running);

        await _commands.StartAsync("laptop-7", Ct);
        Assert.Equal(["stop laptop-7", "start laptop-7"], _machine.Steps);
        Assert.Equal("laptop-7 is online.", _terminal.Lines[^1]);
    }

    [Fact]
    public async Task Worker_is_started_only_when_asked_to()
    {
        (_machine.InHerdr, _machine.Installed) = (true, true);

        await _commands.AddAsync(new AddWorker("agent@laptop", Yes: true), Ct);
        Assert.DoesNotContain("start laptop-7", _machine.Steps);
        Assert.Equal(
            ["SSH key for the forge account it pushes as:", "  ssh-ed25519 AAAAworker", "laptop-7 has no components, so no agent to do tasks with.", "Added laptop-7, not started."],
            _terminal.Lines.Where(l => !l.StartsWith("No components", StringComparison.Ordinal)));

        await _commands.AddAsync(new AddWorker("agent@laptop", Autostart: true), Ct);
        Assert.Contains("start laptop-7", _machine.Steps);
    }

    [Fact]
    public async Task Removed_worker_loses_its_tunnel_and_the_key()
    {
        await _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"]), Ct);
        _machine.Steps.Clear();

        await _commands.RemoveAsync("laptop-7", yes: true, force: false, Ct);

        Assert.Equal(["take the key off", "remove tunnel laptop-7"], _machine.Steps);
        Assert.True(_machine.Installed);
    }

    [Fact]
    public async Task Unreachable_worker_is_removed_only_by_force()
    {
        await _commands.AddAsync(new AddWorker("agent@laptop", Repositories: ["app"]), Ct);
        _machine.Reachable = false;

        await Assert.ThrowsAsync<CliException>(() => _commands.RemoveAsync("laptop-7", yes: true, force: false, Ct));
        Assert.Single(_master.Tunnels);

        await _commands.RemoveAsync("laptop-7", yes: true, force: true, Ct);
        Assert.Empty(_master.Tunnels);
        Assert.Contains(_terminal.Lines, l => l.Contains("key is still in", StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_has_workers_with_and_without_tunnels()
    {
        _machine.Installed = true;
        _master.Tunnels["other"] = new TunnelInfo("other", "agent@other", [4222], [], "Down", DateTimeOffset.UtcNow, "Connection timed out");

        await _commands.ListAsync(Ct);

        Assert.Equal(
            [
                "WORKER    STATE           VERSION  TUNNEL",
                "laptop-7  offline         1.2.0    -",
                "other     not registered  -        Down, agent@other: Connection timed out",
            ],
            _terminal.Lines);
    }
}
