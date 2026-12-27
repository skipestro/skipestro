using System.Collections.Concurrent;
using System.Text.Json;
using AgentSwarm.Master.Catalog;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tunnels;

/// <summary>Keeps every tunnel of the <see cref="TunnelStore"/> connected and knows how each is doing.</summary>
public sealed class TunnelService(
    TunnelStore store,
    TunnelConnection connection,
    ICatalog catalog,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<TunnelService> logger,
    WorkerSupervisor? supervisor = null) : BackgroundService
{
    private readonly ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _changed = new(0);

    public async Task<IReadOnlyList<TunnelView>> ListAsync(CancellationToken cancellationToken) =>
        (await store.ListAsync(cancellationToken)).Select(View).ToList();

    /// <summary>Adds or replaces a tunnel and connects it.</summary>
    public async Task<TunnelView> SaveAsync(Tunnel tunnel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        await store.SaveAsync(tunnel, cancellationToken);
        _changed.Release();
        return View(tunnel);
    }

    /// <summary>Closes a tunnel for good; returns false if there is none of that name.</summary>
    public async Task<bool> RemoveAsync(string name, CancellationToken cancellationToken)
    {
        var removed = await store.RemoveAsync(name, cancellationToken);
        _changed.Release();
        return removed;
    }

    public override void Dispose()
    {
        _changed.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var wait = Timeout.InfiniteTimeSpan;
                var seen = catalog.Current;
                try
                {
                    await ApplyAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not bring the tunnels in line with the database.");
                    wait = options.Value.Tunnels.RetryDelay;
                }

                // Another repository may be on a port the tunnels lack.
                using var woken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(_changed.WaitAsync(wait, woken.Token), catalog.ChangedAsync(seen, woken.Token));
                await woken.CancelAsync();
                stoppingToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            await Task.WhenAll(_runs.Values.Select(StopAsync));
        }
    }

    /// <summary>Starts the tunnels that are new or changed, and stops those that are gone.</summary>
    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        var wanted = (await store.ListAsync(cancellationToken)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var (name, run) in _runs)
        {
            if (!wanted.TryGetValue(name, out var tunnel) || Fingerprint(tunnel) != run.Fingerprint)
            {
                await StopAsync(run);
                _runs.TryRemove(name, out _);
            }
        }

        foreach (var tunnel in wanted.Values.Where(t => !_runs.ContainsKey(t.Name)))
        {
            var run = new Run(Fingerprint(tunnel), PortsOf(tunnel), new Status(TunnelState.Connecting, timeProvider.GetUtcNow(), null));
            run.Task = KeepAsync(tunnel, run, run.Stop.Token);
            _runs[tunnel.Name] = run;
        }
    }

    private async Task KeepAsync(Tunnel tunnel, Run run, CancellationToken cancellationToken)
    {
        if (tunnel.IsLocal)
        {
            run.Status = new Status(TunnelState.Connected, timeProvider.GetUtcNow(), null);
            return;
        }

        var ports = run.Ports;
        while (!cancellationToken.IsCancellationRequested)
        {
            string error;
            try
            {
                error = await connection.RunAsync(
                    tunnel,
                    ports,
                    () =>
                    {
                        run.Status = new Status(TunnelState.Connected, timeProvider.GetUtcNow(), null);
                        logger.LogInformation("The tunnel to {Tunnel} is up, for ports {Ports}.", tunnel.Name, string.Join(", ", ports));
                    },
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            // Said once, not at every attempt: a machine may be off for days.
            var before = run.Status;
            if (before.State != TunnelState.Down || before.Error != error)
            {
                logger.LogWarning("The tunnel to {Tunnel} is down: {Error}", tunnel.Name, error);
            }

            run.Status = new Status(TunnelState.Down, before.State == TunnelState.Down ? before.Since : timeProvider.GetUtcNow(), error);
            try
            {
                await Task.Delay(options.Value.Tunnels.RetryDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task StopAsync(Run run)
    {
        await run.Stop.CancelAsync();
        await run.Task;
        run.Stop.Dispose();
    }

    private TunnelView View(Tunnel tunnel)
    {
        // A tunnel just changed still has the connection of its old settings for a moment.
        var status = _runs.TryGetValue(tunnel.Name, out var run) && run.Fingerprint == Fingerprint(tunnel)
            ? run.Status
            : new Status(TunnelState.Connecting, timeProvider.GetUtcNow(), null);
        return new TunnelView(
            tunnel.Name, tunnel.Target, PortsOf(tunnel), tunnel.Ports, status.State, status.Since, status.Error, tunnel.Runs, supervisor?.ProblemOf(tunnel.Name));
    }

    private IReadOnlyList<int> PortsOf(Tunnel tunnel) => tunnel.IsLocal ? [] : TunnelPorts.For(options.Value.NatsUrl, catalog.Current.Repositories.Values, tunnel.Ports);

    // Whether the worker is to run changes nothing about the connection.
    private string Fingerprint(Tunnel tunnel) => JsonSerializer.Serialize(tunnel with { Runs = false, Ports = PortsOf(tunnel) });

    private sealed record Status(TunnelState State, DateTimeOffset Since, string? Error);

    private sealed class Run(string fingerprint, IReadOnlyList<int> ports, Status status)
    {
        private volatile Status _status = status;

        public string Fingerprint { get; } = fingerprint;

        public IReadOnlyList<int> Ports { get; } = ports;

        public CancellationTokenSource Stop { get; } = new();

        public Task Task { get; set; } = Task.CompletedTask;

        public Status Status
        {
            get => _status;
            set => _status = value;
        }
    }
}
