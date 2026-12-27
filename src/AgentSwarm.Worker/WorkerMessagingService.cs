using System.Threading.Channels;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Nats;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Components;
using AgentSwarm.Worker.Execution;
using Dapper;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Worker;

/// <summary>
/// Registers the worker with the master, then consumes its commands and sends its heartbeats. It registers again
/// each time its NATS connection is restored, listing the tasks it holds, so that the master can settle any
/// difference between its records and the worker's, and each time what its agents and components can do has changed.
/// </summary>
public sealed class WorkerMessagingService(
    INatsConnection nats,
    INatsJSContext jetStream,
    SqliteDatabase database,
    InboxProcessor inboxProcessor,
    WorkerCommandApplier commandApplier,
    IOptions<WorkerOptions> options,
    IAgentRuntime runtime,
    ComponentChecker checker,
    TimeProvider timeProvider,
    ILogger<WorkerMessagingService> logger,
    WorkerGate? gate = null) : BackgroundService
{
    private readonly WorkerGate _gate = gate ?? new WorkerGate();

    // One at a time, so that the master hears of a change last.
    private readonly SemaphoreSlim _registering = new(1, 1);
    private volatile IReadOnlyList<WorkerComponent> _components = [];

    public override void Dispose()
    {
        _registering.Dispose();
        base.Dispose();
    }

    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RegisterRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RefusedRetryDelay = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        await CheckComponentsAsync(stoppingToken);
        if (!_components.Any(c => c.Kind == WorkerComponent.AgentKind))
        {
            logger.LogWarning("No agent is set up: add one to the section Agents and restart the worker. The master gives it no tasks until then.");
        }

        await RegisterAsync(settings, stoppingToken);

        // Watched only once the first connection is made, so that opening it is not taken for a reconnection.
        var reconnected = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        ValueTask OnOpened(object? sender, NatsEventArgs args)
        {
            reconnected.Writer.TryWrite(true);
            return ValueTask.CompletedTask;
        }

        nats.ConnectionOpened += OnOpened;
        try
        {
            var consumer = await StreamTopology.GetWorkerConsumerAsync(jetStream, settings.Id, logger, stoppingToken);
            logger.LogInformation("Worker {WorkerId} is waiting for tasks.", settings.Id);
            await Task.WhenAll(
                ConsumeCommandsAsync(consumer, settings, stoppingToken),
                SendHeartbeatsAsync(settings, stoppingToken),
                RegisterOnReconnectAsync(settings, reconnected.Reader, stoppingToken),
                RegisterOnChangeAsync(settings, stoppingToken));
        }
        finally
        {
            nats.ConnectionOpened -= OnOpened;
        }
    }

    /// <summary>
    /// Applies the master's commands. One of another protocol version means that the master changed its version while the
    /// connection held: the worker registers anew, which goes on until the master takes it, and only then reads on.
    /// </summary>
    private async Task ConsumeCommandsAsync(INatsJSConsumer consumer, WorkerOptions settings, CancellationToken stoppingToken)
    {
        while (true)
        {
            await EnvelopeConsumer.RunAsync(consumer, inboxProcessor, commandApplier.HandleAsync, logger, stoppingToken, ownProtocolOnly: true);
            stoppingToken.ThrowIfCancellationRequested();
            await RegisterAsync(settings, stoppingToken);
            await Task.Delay(RefusedRetryDelay, timeProvider, stoppingToken);
        }
    }

    /// <summary>
    /// Registers again every time the connection to NATS is restored: the master may have lost track of the worker
    /// meanwhile, or have changed its tasks, and the worker may have lost some.
    /// </summary>
    internal async Task RegisterOnReconnectAsync(WorkerOptions settings, ChannelReader<bool> reconnected, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var _ in reconnected.ReadAllAsync(stoppingToken))
            {
                logger.LogInformation("The connection to NATS is restored; registering again.");
                await RegisterAsync(settings, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The worker stops.
        }
    }

    /// <summary>
    /// Checks the agents and components every <see cref="WorkerOptions.ComponentCheckInterval"/> and registers again if
    /// anything changed, so that the master gives the worker what it can do now.
    /// </summary>
    private async Task RegisterOnChangeAsync(WorkerOptions settings, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(settings.ComponentCheckInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (await CheckComponentsAsync(stoppingToken))
                    {
                        await RegisterAsync(settings, stoppingToken);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Thrown on, it would stop the worker with the task it runs.
                    logger.LogError(ex, "The components could not be checked; trying again.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The worker stops.
        }
    }

    /// <summary>
    /// Tells the master every <see cref="WorkerOptions.HeartbeatInterval"/> that the worker is alive. A heartbeat
    /// that cannot be sent is only logged: the next one goes out on time, and the master needs none of them.
    /// </summary>
    private async Task SendHeartbeatsAsync(WorkerOptions settings, CancellationToken stoppingToken)
    {
        var subject = Subjects.WorkerHeartbeat(settings.Id);
        using var timer = new PeriodicTimer(settings.HeartbeatInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await nats.PublishAsync(
                        subject,
                        ProtocolJson.Serialize(new Heartbeat(timeProvider.GetUtcNow())),
                        serializer: NatsRawSerializer<byte[]>.Default,
                        cancellationToken: stoppingToken);
                }
                catch (NatsException ex)
                {
                    logger.LogWarning("Could not send a heartbeat ({Reason}).", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The worker stops.
        }
    }

    /// <summary>Checks the agents and components, and says whether anything changed since the last time.</summary>
    private async Task<bool> CheckComponentsAsync(CancellationToken cancellationToken)
    {
        var known = _components;
        var found = ComponentChecker.Join(runtime.CheckAgents(), await checker.CheckAsync(cancellationToken));
        if (found.SequenceEqual(known))
        {
            return false;
        }

        foreach (var component in found.Where(c => !c.Ready && !known.Contains(c)))
        {
            logger.LogWarning("{Component} gets no tasks: {Problem}. It is checked again every {Interval}.", component.Name, component.Problem, options.Value.ComponentCheckInterval);
        }

        _components = found;
        return true;
    }

    /// <summary>The tasks the worker holds a row for, except those whose working copy is already being dropped.</summary>
    private async Task<List<HeldAssignment>> HeldTasksAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string TaskId, int Assignment)>(
            "SELECT task_id, assignment FROM local_tasks WHERE status <> @releasing ORDER BY task_id",
            new { releasing = LocalTaskStatus.Releasing });
        return rows.Select(r => new HeldAssignment(r.TaskId, r.Assignment)).ToList();
    }

    /// <summary>
    /// Registers, however long it takes. A worker that is refused stays up without taking tasks until the master
    /// takes it in or changes its version.
    /// </summary>
    private async Task RegisterAsync(WorkerOptions settings, CancellationToken stoppingToken)
    {
        await _registering.WaitAsync(stoppingToken);
        try
        {
            await RegisterUntilAcceptedAsync(settings, stoppingToken);
        }
        finally
        {
            _registering.Release();
        }
    }

    private async Task RegisterUntilAcceptedAsync(WorkerOptions settings, CancellationToken stoppingToken)
    {
        string? refusal = null;
        while (true)
        {
            try
            {
                var components = _components;
                var icons = checker.Icons;
                var request = new RegisterRequest(
                    settings.Id,
                    Protocol.Version,
                    settings.Repositories.Keys.ToList(),
                    components,
                    NodeVersion.Current,
                    await HeldTasksAsync(stoppingToken),
                    icons,
                    settings.Workspaces);
                var reply = await nats.RequestAsync(
                    Subjects.Registration(settings.Id),
                    ProtocolJson.Serialize(request),
                    requestSerializer: NatsRawSerializer<byte[]>.Default,
                    replySerializer: NatsRawSerializer<byte[]>.Default,
                    replyOpts: new NatsSubOpts { Timeout = RegisterTimeout },
                    cancellationToken: stoppingToken);
                var result = ProtocolJson.Deserialize<RegisterReply>(reply.Data ?? []);
                if (!result.Accepted)
                {
                    _gate.Refuse();
                    if (refusal != result.Reason)
                    {
                        refusal = result.Reason;
                        logger.LogError("The master refused worker {WorkerId}: {Reason} It is asked again every {Seconds} s.", settings.Id, refusal, RefusedRetryDelay.TotalSeconds);
                    }

                    await Task.Delay(RefusedRetryDelay, timeProvider, stoppingToken);
                    continue;
                }

                _gate.Accept();
                logger.LogInformation("Registered with the master as {WorkerId} with {Components}.", settings.Id, string.Join(", ", _components.Where(c => c.Ready).Select(c => c.Name)));
                return;
            }
            catch (NatsException ex)
            {
                // The client says only that it could not connect; why, such as a key NATS does not know, is further in.
                logger.LogWarning("The master did not answer the registration ({Reason}); retrying.", ex.GetBaseException().Message);
                await Task.Delay(RegisterRetryDelay, timeProvider, stoppingToken);
            }
        }
    }
}
