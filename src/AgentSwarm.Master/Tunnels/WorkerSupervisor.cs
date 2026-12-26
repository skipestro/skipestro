using System.Collections.Concurrent;
using System.Text.Json;
using AgentSwarm.Master.Updates;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tunnels;

/// <summary>
/// Starts and stops workers on their machines over SSH, and starts again those that are to run (<see cref="Tunnel.Runs"/>)
/// and went offline. A worker that is only cut off is not started twice: its machine tells that it runs. One that was closed
/// to change its version is left to <see cref="WorkerUpdateService"/>, as only the new version may start.
/// </summary>
public sealed class WorkerSupervisor(
    SqliteDatabase database,
    TunnelStore store,
    TunnelConnection connection,
    WorkerUpdates updates,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<WorkerSupervisor> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, Watch> _watches = new(StringComparer.Ordinal);

    private SupervisorOptions Settings => options.Value.Supervisor;

    /// <summary>What keeps a worker that is to run from running, or null.</summary>
    public string? ProblemOf(string name) => _watches.TryGetValue(name, out var watch) ? watch.Problem : null;

    /// <summary>Starts a worker, if it does not run already, and keeps it running from now on.</summary>
    public Task<ControlResult> StartWorkerAsync(string name, CancellationToken cancellationToken) =>
        ControlAsync(name, runs: true, cancellationToken);

    /// <summary>Closes a worker, putting its task aside until it is started again, which is left to a person.</summary>
    public Task<ControlResult> StopWorkerAsync(string name, CancellationToken cancellationToken) =>
        ControlAsync(name, runs: false, cancellationToken);

    /// <summary>
    /// Has a version fetched and tried beside the running worker, which may be started or stopped meanwhile. Null if the
    /// worker is not to run any more.
    /// </summary>
    internal async Task<MachineAnswer?> PrepareAsync(PlannedUpdate update, TimeSpan timeout, CancellationToken cancellationToken) =>
        await FindAsync(update.WorkerId, cancellationToken) is { Runs: true } tunnel
            ? await SendAsync(tunnel, $"prepare {update.Version} {update.Current}", timeout, cancellationToken)
            : null;

    /// <summary>Has the worker closed and started as another version. Null if it is not to run any more.</summary>
    internal async Task<MachineAnswer?> SwitchAsync(PlannedUpdate update, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var watch = _watches.GetOrAdd(update.WorkerId, _ => new Watch());
        await watch.Lock.WaitAsync(cancellationToken);
        try
        {
            if (await FindAsync(update.WorkerId, cancellationToken) is not { Runs: true } tunnel)
            {
                return null;
            }

            watch.Reset();
            return await SendAsync(tunnel, $"switch {update.Version}", timeout, cancellationToken);
        }
        finally
        {
            watch.Lock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // The master was not there to hear the heartbeats that came while it was off.
            await Task.Delay(options.Value.WorkerOfflineAfter, timeProvider, stoppingToken);
            using var timer = new PeriodicTimer(Settings.CheckInterval, timeProvider);
            do
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not look after the workers.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The master stops; the workers go on.
        }
    }

    /// <summary>Looks once after every worker that is to run. Exposed for tests.</summary>
    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        var tunnels = (await store.ListAsync(cancellationToken)).Where(t => t.Runs).ToList();

        // Machines that do not answer hold up no others.
        await Task.WhenAll(tunnels.Select(t => CheckAsync(t.Name, cancellationToken)));
    }

    private async Task CheckAsync(string name, CancellationToken cancellationToken)
    {
        var watch = _watches.GetOrAdd(name, _ => new Watch());
        var now = timeProvider.GetUtcNow();
        if ((await StandingAsync(name, now, cancellationToken)).Online)
        {
            watch.Problem = null;
            if (now - watch.StartedAt >= Settings.StableAfter)
            {
                (watch.Starts, watch.NextAt) = (0, DateTimeOffset.MinValue);
            }

            return;
        }

        if (now < watch.NextAt)
        {
            return;
        }

        await watch.Lock.WaitAsync(cancellationToken);
        try
        {
            // A person may have stopped it since, or started it: then it is given its time.
            now = timeProvider.GetUtcNow();
            var standing = await StandingAsync(name, now, cancellationToken);
            if (await FindAsync(name, cancellationToken) is not { Runs: true } tunnel || standing.Switched || standing.Online || now < watch.NextAt)
            {
                return;
            }

            if (watch.Starts >= Settings.MaxStarts)
            {
                watch.NextAt = DateTimeOffset.MaxValue;
                Fail(name, watch, $"It did not stay up after {watch.Starts} starts and is not started again by itself; its terminal in Herdr says why.");
                return;
            }

            await StartAsync(tunnel, standing.Version, watch, cancellationToken);
        }
        finally
        {
            watch.Lock.Release();
        }
    }

    private async Task<ControlResult> ControlAsync(string name, bool runs, CancellationToken cancellationToken)
    {
        var watch = _watches.GetOrAdd(name, _ => new Watch());
        await watch.Lock.WaitAsync(cancellationToken);
        try
        {
            // Written first: a machine that is off now gets its worker once it is back.
            if (!await store.SetRunsAsync(name, runs, cancellationToken) || await FindAsync(name, cancellationToken) is not { } tunnel)
            {
                _watches.TryRemove(name, out _);
                return new ControlResult(false, null);
            }

            watch.Reset();
            if (runs)
            {
                var standing = await StandingAsync(name, timeProvider.GetUtcNow(), cancellationToken);
                if (standing.Switched)
                {
                    await updates.HurryAsync(name, cancellationToken);
                    return new ControlResult(true, null);
                }

                await StartAsync(tunnel, standing.Version, watch, cancellationToken, asked: true);
                return new ControlResult(true, watch.Problem);
            }

            var error = (await SendAsync(tunnel, "stop", Settings.CommandTimeout, cancellationToken)).Error;
            logger.LogInformation("Worker {Worker} was told to stop: {Outcome}", name, error ?? "it has.");
            return new ControlResult(true, error);
        }
        finally
        {
            watch.Lock.Release();
        }
    }

    private async Task StartAsync(Tunnel tunnel, string? version, Watch watch, CancellationToken cancellationToken, bool asked = false)
    {
        // Named, as one that is ready for a change may lie beside it.
        var command = SemVersion.TryParse(version, out var parsed) ? $"start {parsed.Text}" : "start";
        var (state, error, _, _) = await SendAsync(tunnel, command, Settings.CommandTimeout, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (state == "Started")
        {
            watch.Problem = null;
            watch.StartedAt = now;
            watch.NextAt = now + Settings.StartDelay * Math.Pow(2, watch.Starts);
            watch.Starts++;
            logger.LogInformation("Started worker {Worker}, for the {Count}. time since it last stayed up.", tunnel.Name, watch.Starts);
            return;
        }

        watch.NextAt = now + Settings.RetryDelay;
        if (error is not null)
        {
            Fail(tunnel.Name, watch, error);
        }
        else if (!asked)
        {
            Fail(tunnel.Name, watch, "It runs on its machine but does not reach the master.");
        }
    }

    private async Task<MachineAnswer> SendAsync(Tunnel tunnel, string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        CommandResult result;
        try
        {
            result = await connection.RunCommandAsync(tunnel, command, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new MachineAnswer(null, $"Its machine did not answer within {timeout.TotalSeconds:0} seconds.", Again: true);
        }

        MachineAnswer? answer = null;
        try
        {
            answer = JsonSerializer.Deserialize<MachineAnswer>(result.Output, Json);
        }
        catch (JsonException)
        {
            // Not from the script.
        }

        return answer switch
        {
            { Error: not null } or { State: not null } => answer,
            _ when result.ExitCode == 255 => new MachineAnswer(null, $"Its machine cannot be reached: {LastLine(result.Error)}", Again: true),
            _ => new MachineAnswer(null, "Its machine does not let the master start and stop it yet: run 'agentswarm worker add' for it again, with the worker closed."),
        };
    }

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "ssh said nothing.";

    // Said once, not at every attempt: a machine may be off for days.
    private void Fail(string name, Watch watch, string problem)
    {
        if (watch.Problem != problem)
        {
            logger.LogWarning("Worker {Worker} is to run but does not: {Problem}", name, problem);
        }

        watch.Problem = problem;
    }

    private async Task<Tunnel?> FindAsync(string name, CancellationToken cancellationToken) =>
        (await store.ListAsync(cancellationToken)).FirstOrDefault(t => t.Name == name);

    private async Task<Standing> StandingAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await database.OpenAsync(cancellationToken);
        return await db.QueryFirstOrDefaultAsync<Standing>(
            """
            SELECT COALESCE(w.last_seen_at >= @since, 0) AS Online, w.version AS Version, COALESCE(u.switched, 0) AS Switched
            FROM workers w LEFT JOIN worker_updates u ON u.worker_id = w.id
            WHERE w.id = @name
            """,
            new { name, since = (now - options.Value.WorkerOfflineAfter).ToString("O") }) ?? new Standing();
    }

    /// <summary>What the database knows of a worker, nothing of one that never registered.</summary>
    private sealed class Standing
    {
        public bool Online { get; init; }

        public string? Version { get; init; }

        public bool Switched { get; init; }
    }

    /// <summary>What was tried with a worker since the master started. Its semaphore is never disposed, as it needs no handle.</summary>
    private sealed class Watch
    {
        private volatile string? _problem;

        public SemaphoreSlim Lock { get; } = new(1, 1);

        public int Starts { get; set; }

        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset NextAt { get; set; } = DateTimeOffset.MinValue;

        public string? Problem
        {
            get => _problem;
            set => _problem = value;
        }

        public void Reset() => (Starts, StartedAt, NextAt, Problem) = (0, DateTimeOffset.MinValue, DateTimeOffset.MinValue, null);
    }
}

/// <summary>What <c>control.ps1</c> on a worker's machine answers, or why it did not.</summary>
/// <param name="Again">The same command may work later: the machine, or NATS from there, cannot be reached.</param>
/// <param name="Unchanged">The worker was to change its version and could not even be closed.</param>
internal sealed record MachineAnswer(string? State, string? Error, bool Again = false, bool Unchanged = false);

/// <summary>What came of starting or stopping a worker: whether the master knows its machine, and what went wrong there.</summary>
public sealed record ControlResult(bool Known, string? Error);
