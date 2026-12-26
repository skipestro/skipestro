using AgentSwarm.Master.Tunnels;
using AgentSwarm.Master.Updates;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Tests;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

/// <summary>Starting and stopping workers over the fake ssh, at a time the test sets.</summary>
public sealed class WorkerSupervisorTests : IAsyncLifetime
{
    private readonly MasterOptions _options = new();
    private readonly Clock _clock = new();
    private TestDatabase _db = null!;
    private TunnelKey _key = null!;
    private WorkerSupervisor _supervisor = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var ssh = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AgentSwarm.FakeSsh.exe" : "AgentSwarm.FakeSsh");
        (_options.Tunnels.SshCommand, _options.Tunnels.SshKeygenCommand) = (ssh, ssh);
        var options = Options.Create(_options);
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        _key = new TunnelKey(_db.Database, options);
        await _key.GetPublicKeyAsync(Ct);
        _supervisor = new WorkerSupervisor(
            _db.Database,
            new TunnelStore(_db.Database),
            new TunnelConnection(_key, options, NullLogger<TunnelConnection>.Instance),
            new WorkerUpdates(_db.Database, new WorkerRelease(new ReleaseTrust(null), NullLogger<WorkerRelease>.Instance)),
            options,
            _clock,
            NullLogger<WorkerSupervisor>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        _supervisor.Dispose();
        _key.Dispose();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Worker_that_goes_down_is_started_again_until_it_is_stopped()
    {
        await AddMachineAsync("up");
        await _supervisor.CheckAsync(Ct);
        Assert.Empty(Commands());

        Answer("""{"state":"Started"}""");
        Assert.Equal(new ControlResult(true, null), await _supervisor.StartWorkerAsync("w1", Ct));
        await SeenAsync();
        await _supervisor.CheckAsync(Ct);
        Assert.Equal(["up start"], Commands());

        _clock.Now += TimeSpan.FromMinutes(20);
        await _supervisor.CheckAsync(Ct);
        Assert.Equal(["up start", "up start"], Commands());

        Answer("""{"state":"Stopped"}""");
        Assert.Equal(new ControlResult(true, null), await _supervisor.StopWorkerAsync("w1", Ct));
        _clock.Now += TimeSpan.FromMinutes(20);
        await _supervisor.CheckAsync(Ct);
        Assert.Equal(["up start", "up start", "up stop"], Commands());
    }

    [Fact]
    public async Task Worker_that_a_person_is_starting_is_not_started_by_a_check_as_well()
    {
        await AddMachineAsync("up");
        Answer("""{"state":"Started"}""");
        var hold = Path.Combine(_key.Folder, "hold");
        await File.WriteAllTextAsync(hold, "", Ct);
        var start = _supervisor.StartWorkerAsync("w1", Ct);
        while (Commands().Length == 0)
        {
            await Task.Delay(20, Ct);
        }

        var check = _supervisor.CheckAsync(Ct);
        Assert.False(check.IsCompleted);

        File.Delete(hold);
        Assert.Equal(new ControlResult(true, null), await start);
        await check;
        Assert.Equal(["up start"], Commands());
        Assert.Null(_supervisor.ProblemOf("w1"));
    }

    [Fact]
    public async Task Worker_that_never_stays_is_given_ever_more_time_and_then_left_to_a_person()
    {
        await AddMachineAsync("up");
        Answer("""{"state":"Started"}""");
        await _supervisor.StartWorkerAsync("w1", Ct);

        // Not before it had its time.
        _clock.Now += TimeSpan.FromSeconds(50);
        await _supervisor.CheckAsync(Ct);
        Assert.Single(Commands());

        // Up for a moment, as one that dies of its task is.
        await SeenAsync();
        await _supervisor.CheckAsync(Ct);
        for (var i = 0; i < 20; i++)
        {
            _clock.Now += TimeSpan.FromMinutes(30);
            await _supervisor.CheckAsync(Ct);
        }

        Assert.Equal(_options.Supervisor.MaxStarts, Commands().Length);
        Assert.Contains("after 5 starts", _supervisor.ProblemOf("w1"), StringComparison.Ordinal);

        await _supervisor.StartWorkerAsync("w1", Ct);
        Assert.Null(_supervisor.ProblemOf("w1"));
        Assert.Equal(_options.Supervisor.MaxStarts + 1, Commands().Length);
    }

    [Fact]
    public async Task Worker_that_stayed_up_starts_with_a_clean_slate()
    {
        await AddMachineAsync("up");
        Answer("""{"state":"Started"}""");
        await _supervisor.StartWorkerAsync("w1", Ct);
        for (var i = 0; i < 2 * _options.Supervisor.MaxStarts; i++)
        {
            _clock.Now += TimeSpan.FromMinutes(15);
            await SeenAsync();
            await _supervisor.CheckAsync(Ct);
            _clock.Now += TimeSpan.FromMinutes(5);
            await _supervisor.CheckAsync(Ct);
        }

        Assert.Equal(1 + 2 * _options.Supervisor.MaxStarts, Commands().Length);
        Assert.Null(_supervisor.ProblemOf("w1"));
    }

    [Theory]
    [InlineData("up", """{"state":"Running"}""", "does not reach the master")]
    [InlineData("up", """{"error":"hc ls failed"}""", "hc ls failed")]
    [InlineData("up", null, "agentswarm worker add")]
    [InlineData("up", "Welcome!", "agentswarm worker add")]
    [InlineData("off", null, "Connection timed out")]
    public async Task What_keeps_a_worker_down_is_told_and_does_not_count_as_a_start(string host, string? answer, string problem)
    {
        await AddMachineAsync(host);
        await new TunnelStore(_db.Database).SetRunsAsync("w1", true, Ct);
        if (answer is not null)
        {
            Answer(answer);
        }

        for (var i = 0; i < 2 * _options.Supervisor.MaxStarts; i++)
        {
            await _supervisor.CheckAsync(Ct);
            _clock.Now += TimeSpan.FromMinutes(2);
        }

        Assert.Equal(2 * _options.Supervisor.MaxStarts, Commands().Length);
        Assert.Contains(problem, _supervisor.ProblemOf("w1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Machine_that_is_off_gets_its_worker_once_it_is_back()
    {
        await AddMachineAsync("off");

        Assert.Contains("cannot be reached", (await _supervisor.StartWorkerAsync("w1", Ct)).Error, StringComparison.Ordinal);

        await AddMachineAsync("up");
        Answer("""{"state":"Started"}""");
        _clock.Now += TimeSpan.FromMinutes(2);
        await _supervisor.CheckAsync(Ct);
        Assert.Equal(["off start", "up start"], Commands());
        Assert.Null(_supervisor.ProblemOf("w1"));
    }

    [Fact]
    public async Task Worker_is_started_as_the_version_it_was_but_not_once_it_was_closed_for_another()
    {
        await AddMachineAsync("up");
        await SeenAsync("1.0.0+abc");
        await new TunnelStore(_db.Database).SetRunsAsync("w1", true, Ct);
        Answer("""{"state":"Started"}""");
        _clock.Now += TimeSpan.FromMinutes(20);
        await _supervisor.CheckAsync(Ct);
        Assert.Equal(["up start 1.0.0"], Commands());

        await using (var connection = await _db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync("INSERT INTO worker_updates (worker_id, version, state, switched, error) VALUES ('w1', '2.0.0', 'Switching', 1, 'Broken.')");
        }

        _clock.Now += TimeSpan.FromMinutes(20);
        await _supervisor.CheckAsync(Ct);
        Assert.Equal(new ControlResult(true, null), await _supervisor.StartWorkerAsync("w1", Ct));

        // Left to the update, which is to try again.
        Assert.Single(Commands());
        await using var after = await _db.Database.OpenAsync(Ct);
        Assert.Null(await after.ExecuteScalarAsync<string?>("SELECT error FROM worker_updates"));
    }

    [Fact]
    public async Task Worker_without_a_machine_is_not_known() =>
        Assert.False((await _supervisor.StartWorkerAsync("w2", Ct)).Known);

    private Task AddMachineAsync(string host) =>
        new TunnelStore(_db.Database).SaveAsync(new Tunnel("w1", $"agent@{host}", ["ssh-ed25519 AAAA"], []), Ct);

    private void Answer(string json) => File.WriteAllText(Path.Combine(_key.Folder, "answer.json"), json);

    private string[] Commands() =>
        File.Exists(Path.Combine(_key.Folder, "commands.log")) ? File.ReadAllLines(Path.Combine(_key.Folder, "commands.log")) : [];

    private async Task SeenAsync(string? version = null)
    {
        await using var connection = await _db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync(
            """
            INSERT INTO workers (id, protocol_version, repositories, version, registered_at, last_seen_at) VALUES ('w1', 3, '[]', @version, @now, @now)
            ON CONFLICT (id) DO UPDATE SET last_seen_at = excluded.last_seen_at
            """,
            new { version, now = _clock.Now.ToString("O") });
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
