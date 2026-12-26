using System.Collections.Concurrent;
using System.Text.Json;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tunnels;

/// <summary>
/// Starts and stops workers on their machines over SSH, and starts again those that are to run (<see cref="Tunnel.Runs"/>)
/// and went offline. A worker that is only cut off is not started twice: its machine tells that it runs.
/// </summary>
public sealed class WorkerSupervisor(
    SqliteDatabase database,
    TunnelStore store,
    TunnelConnection connection,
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
        ControlAsync(name, runs: true, "start", cancellationToken);

    /// <summary>Closes a worker, putting its task aside until it is started again, which is left to a person.</summary>
    public Task<ControlResult> StopWorkerAsync(string name, CancellationToken cancellationToken) =>
        ControlAsync(name, runs: false, "stop", cancellationToken);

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
        if (await IsOnlineAsync(name, now, cancellationToken))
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
            // A person may have stopped it since.
            if (await FindAsync(name, cancellationToken) is not { Runs: true } tunnel)
            {
                return;
            }

            if (watch.Starts >= Settings.MaxStarts)
            {
                watch.NextAt = DateTimeOffset.MaxValue;
                Fail(name, watch, $"It did not stay up after {watch.Starts} starts and is not started again by itself; its terminal in Herdr says why.");
                return;
            }

            await StartAsync(tunnel, watch, cancellationToken);
        }
        finally
        {
            watch.Lock.Release();
        }
    }

    private async Task<ControlResult> ControlAsync(string name, bool runs, string command, CancellationToken cancellationToken)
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
                await StartAsync(tunnel, watch, cancellationToken, asked: true);
                return new ControlResult(true, watch.Problem);
            }

            var (_, error) = await CommandAsync(tunnel, command, cancellationToken);
            logger.LogInformation("Worker {Worker} was told to stop: {Outcome}", name, error ?? "it has.");
            return new ControlResult(true, error);
        }
        finally
        {
            watch.Lock.Release();
        }
    }

    private async Task StartAsync(Tunnel tunnel, Watch watch, CancellationToken cancellationToken, bool asked = false)
    {
        var (state, error) = await CommandAsync(tunnel, "start", cancellationToken);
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

    private async Task<(string? State, string? Error)> CommandAsync(Tunnel tunnel, string command, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Settings.CommandTimeout);
        CommandResult result;
        try
        {
            result = await connection.RunCommandAsync(tunnel, command, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"Its machine did not answer within {Settings.CommandTimeout.TotalSeconds:0} seconds.");
        }

        Answer? answer = null;
        try
        {
            answer = JsonSerializer.Deserialize<Answer>(result.Output, Json);
        }
        catch (JsonException)
        {
            // Not from the script.
        }

        return answer switch
        {
            { Error: { } error } => (null, error),
            { State: { } state } => (state, null),
            _ when result.ExitCode == 255 => (null, $"Its machine cannot be reached: {LastLine(result.Error)}"),
            _ => (null, $"Its machine does not let the master start and stop it yet: run 'agentswarm worker add' for it again, with the worker closed."),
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

    private async Task<bool> IsOnlineAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await database.OpenAsync(cancellationToken);
        return await db.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM workers WHERE id = @name AND last_seen_at >= @since",
            new { name, since = (now - options.Value.WorkerOfflineAfter).ToString("O") }) > 0;
    }

    private sealed record Answer(string? State, string? Error);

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

/// <summary>What came of starting or stopping a worker: whether the master knows its machine, and what went wrong there.</summary>
public sealed record ControlResult(bool Known, string? Error);
