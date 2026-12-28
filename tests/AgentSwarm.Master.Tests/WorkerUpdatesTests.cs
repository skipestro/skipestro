using AgentSwarm.Contracts;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Tunnels;
using AgentSwarm.Master.Updates;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

/// <summary>Brings workers to another version over the fake ssh, step by step, at a time the test sets.</summary>
public sealed class WorkerUpdatesTests : IAsyncLifetime
{
    private const string Prepared = """{"state":"Prepared"}""";
    private const string Started = """{"state":"Started"}""";

    private readonly ManualClock _clock = new();
    private readonly WorkerRelease _release = new(new ReleaseTrust(null), NullLogger<WorkerRelease>.Instance) { Version = "2.0.0" };
    private TestDatabase _db = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;
    private TaskStore _tasks = null!;
    private TunnelStore _tunnels = null!;
    private TunnelKey _key = null!;
    private WorkerUpdates _updates = null!;
    private WorkerSupervisor _supervisor = null!;
    private WorkerUpdateService _service = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var ssh = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AgentSwarm.FakeSsh.exe" : "AgentSwarm.FakeSsh");
        var options = Options.Create(new MasterOptions
        {
            Repositories = { ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git" } },
            Tunnels = { SshCommand = ssh, SshKeygenCommand = ssh },
        });
        _registry = new WorkerRegistry(_db.Database, options, _clock);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _scheduler = new Scheduler(
            _db.Database, new Outbox("master", TimeProvider.System), new FakeForges([]), new FakeCatalog(options.Value), options, _clock, NullLogger<Scheduler>.Instance);
        _tunnels = new TunnelStore(_db.Database);
        _key = new TunnelKey(_db.Database, options);
        await _key.GetPublicKeyAsync(Ct);
        _updates = new WorkerUpdates(_db.Database, _release);
        _supervisor = new WorkerSupervisor(
            _db.Database, _tunnels, new TunnelConnection(_key, options, NullLogger<TunnelConnection>.Instance), _updates, options, _clock, NullLogger<WorkerSupervisor>.Instance);
        _service = new WorkerUpdateService(null!, _release, _updates, _supervisor, options, _clock, NullLogger<WorkerUpdateService>.Instance);
        await AddAsync("w1");
    }

    public async ValueTask DisposeAsync()
    {
        _service.Dispose();
        _supervisor.Dispose();
        _key.Dispose();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Worker_is_changed_once_the_version_is_ready_and_its_task_is_done()
    {
        var first = await _tasks.CreateAsync("app", "First", "", Ct);
        await RoundAsync(Prepared);
        Assert.Equal(new WorkerUpdateView("2.0.0", UpdateState.Draining, false, false, null), await ViewAsync());

        // Its last one, given before the version was ready.
        await SetStatusAsync(first.Id, SwarmTaskStatus.Running, "w1");
        await _tasks.CreateAsync("app", "Second", "", Ct);
        await RoundAsync(Started);
        await SetStatusAsync(first.Id, SwarmTaskStatus.InReview, "w1");
        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(["up prepare 2.0.0 1.0.0"], Commands());

        await RoundAsync(Started);
        Assert.Equal(new WorkerUpdateView("2.0.0", UpdateState.Switching, false, true, null), await ViewAsync());
        await RoundAsync(Started);
        Assert.Equal(["up prepare 2.0.0 1.0.0", "up switch 2.0.0"], Commands());
        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));

        await RegisterAsync("w1", "2.0.0+def");
        await RoundAsync(Started);
        Assert.Null(await ViewAsync());
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
        Assert.Equal(2, Commands().Length);
    }

    [Fact]
    public async Task Worker_works_on_while_a_version_is_prepared_and_after_it_failed_its_check()
    {
        await _updates.PlanAsync(Ct);
        await _tasks.CreateAsync("app", "First", "", Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));

        await RoundAsync("""{"error":"Broken."}""");
        await RoundAsync(Prepared);
        Assert.Equal(new WorkerUpdateView("2.0.0", UpdateState.Preparing, false, false, "Broken."), await ViewAsync());
        Assert.Single(Commands());

        // Another try waits for the task all the same.
        Assert.True(await _updates.HurryAsync("w1", Ct));
        await RoundAsync(Prepared);
        await RoundAsync(Started);
        Assert.Equal(new WorkerUpdateView("2.0.0", UpdateState.Draining, false, false, null), await ViewAsync());

        Assert.True(await _updates.HurryAsync("w1", Ct));
        await RoundAsync(Started);
        Assert.Equal("up switch 2.0.0", Commands()[^1]);
    }

    [Fact]
    public async Task Worker_that_does_not_come_back_is_left_to_a_person()
    {
        await SwitchAsync();
        _clock.Now += TimeSpan.FromMinutes(6);
        await RoundAsync(Started);
        var failed = await ViewAsync();
        Assert.True(failed is { State: UpdateState.Switching, Down: true });
        Assert.Contains("has not registered", failed!.Error, StringComparison.Ordinal);
        await RoundAsync(Started);
        Assert.Equal(2, Commands().Length);

        Assert.True(await _updates.HurryAsync("w1", Ct));
        await RoundAsync(Started);
        Assert.Equal("up switch 2.0.0", Commands()[^1]);
        Assert.Equal(3, Commands().Length);
    }

    [Fact]
    public async Task Worker_that_could_not_be_closed_goes_on_as_it_was()
    {
        await RoundAsync(Prepared);
        await RoundAsync("""{"error":"Close it by hand.","unchanged":true}""");

        Assert.Equal(new WorkerUpdateView("2.0.0", UpdateState.Draining, false, false, "Close it by hand."), await ViewAsync());
        await _tasks.CreateAsync("app", "First", "", Ct);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
    }

    [Fact]
    public async Task Machine_that_cannot_be_reached_is_no_failure()
    {
        await _tunnels.SaveAsync(new Tunnel("w1", "agent@off", ["ssh-ed25519 AAAA"], []), Ct);
        await RoundAsync(Prepared);
        await RoundAsync(Prepared);
        Assert.Single(Commands());

        await _tunnels.SaveAsync(new Tunnel("w1", "agent@up", ["ssh-ed25519 AAAA"], []), Ct);
        _clock.Now += TimeSpan.FromMinutes(2);
        await RoundAsync("""{"error":"NATS is off.","again":true}""");
        Assert.Null((await ViewAsync())!.Error);

        _clock.Now += TimeSpan.FromMinutes(2);
        await RoundAsync(Prepared);
        Assert.Equal(UpdateState.Draining, (await ViewAsync())!.State);
    }

    [Fact]
    public async Task Next_version_is_prepared_afresh_even_for_a_worker_that_is_off_after_the_last()
    {
        await RoundAsync("""{"error":"Broken."}""");
        _release.Version = "2.1.0";
        await RoundAsync(Prepared);
        Assert.Equal("up prepare 2.1.0 1.0.0", Commands()[^1]);
        await RoundAsync("""{"error":"The disk is full."}""");
        Assert.True((await ViewAsync()) is { Down: true, Error: not null });

        // Without one, as in a development run of the master, nothing brings the old version back either.
        _release.Version = null;
        await RoundAsync(Started);
        Assert.True((await ViewAsync()) is { Version: "2.1.0", Down: true });

        _release.Version = "2.2.0";
        await RoundAsync(Prepared);
        Assert.Equal(new WorkerUpdateView("2.2.0", UpdateState.Draining, false, true, null), await ViewAsync());
    }

    [Fact]
    public async Task Only_workers_that_are_behind_and_that_the_master_runs_are_changed()
    {
        await AddAsync("newer", "3.0.0");
        await AddAsync("same", "2.0.0+abc");
        await AddAsync("stopped", runs: false);
        await RegisterAsync("alone", "1.0.0");
        await AddAsync("w2");

        Assert.Equal(["w1", "w2"], (await _updates.PlanAsync(Ct)).Select(u => u.WorkerId));
        Assert.False(await _updates.HurryAsync("stopped", Ct));

        // A worker told to stop is let be, until it is started again.
        await _tunnels.SetRunsAsync("w2", false, Ct);
        Assert.Equal(["w1"], (await _updates.PlanAsync(Ct)).Select(u => u.WorkerId));
        _release.Version = null;
        Assert.Empty(await _updates.PlanAsync(Ct));
        Assert.Null(await ViewAsync());
    }

    private async Task SwitchAsync()
    {
        await RoundAsync(Prepared);
        await RoundAsync(Started);
        Assert.Equal(["up prepare 2.0.0 1.0.0", "up switch 2.0.0"], Commands());
    }

    private async Task RoundAsync(string answer)
    {
        await File.WriteAllTextAsync(Path.Combine(_key.Folder, "answer.json"), answer, Ct);
        foreach (var update in await _updates.PlanAsync(Ct))
        {
            await _service.AdvanceAsync(update, Ct);
        }
    }

    private string[] Commands() =>
        File.Exists(Path.Combine(_key.Folder, "commands.log")) ? File.ReadAllLines(Path.Combine(_key.Folder, "commands.log")) : [];

    private async Task<WorkerUpdateView?> ViewAsync() => (await _registry.ListAsync(Ct)).Single(w => w.Id == "w1").Update;

    private async Task AddAsync(string id, string version = "1.0.0+abc", bool runs = true)
    {
        await _tunnels.SaveAsync(new Tunnel(id, "agent@up", ["ssh-ed25519 AAAA"], []), Ct);
        await _tunnels.SetRunsAsync(id, runs, Ct);
        await RegisterAsync(id, version);
    }

    private Task<RegisterReply> RegisterAsync(string id, string version) =>
        _registry.RegisterAsync(new RegisterRequest(id, Protocol.Version, ["app"], [WorkerComponent.Agent("claude")], version), Ct);

    private async Task SetStatusAsync(string task, string status, string worker)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync("UPDATE tasks SET status = @status WHERE id = @task", new { task, status });
        await connection.GiveAsync(task, worker);
    }
}
