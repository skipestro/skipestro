using System.Threading.Channels;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Nats;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Agents.Claude;
using AgentSwarm.Worker.Execution;
using Dapper;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Worker;

/// <summary>
/// Registers the worker with the master, then consumes its commands and sends its heartbeats. It registers again
/// each time its NATS connection is restored, listing the tasks it holds, so that the master can settle any
/// difference between its records and the worker's.
/// </summary>
public sealed class WorkerMessagingService(
    INatsConnection nats,
    INatsJSContext jetStream,
    SqliteDatabase database,
    InboxProcessor inboxProcessor,
    WorkerCommandApplier commandApplier,
    IOptions<WorkerOptions> options,
    IOptions<AgentsOptions> agents,
    TimeProvider timeProvider,
    ILogger<WorkerMessagingService> logger) : BackgroundService
{
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RegisterRetryDelay = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        await StreamTopology.EnsureStreamsAsync(jetStream, logger, stoppingToken);
        var auth = DetectAuth();
        await RegisterAsync(settings, auth, stoppingToken);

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
            var consumer = await StreamTopology.EnsureWorkerConsumerAsync(jetStream, settings.Id, logger, stoppingToken);
            logger.LogInformation("Worker {WorkerId} is waiting for tasks.", settings.Id);
            await Task.WhenAll(
                EnvelopeConsumer.RunAsync(consumer, inboxProcessor, commandApplier.HandleAsync, logger, stoppingToken),
                SendHeartbeatsAsync(settings, stoppingToken),
                RegisterOnReconnectAsync(settings, auth, reconnected.Reader, stoppingToken));
        }
        finally
        {
            nats.ConnectionOpened -= OnOpened;
        }
    }

    /// <summary>
    /// Registers again every time the connection to NATS is restored: the master may have lost track of the worker
    /// meanwhile, or have changed its tasks, and the worker may have lost some. A refusal is only logged: the worker
    /// is registered, and the next reconnection tries again.
    /// </summary>
    internal async Task RegisterOnReconnectAsync(WorkerOptions settings, AgentAuth auth, ChannelReader<bool> reconnected, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var _ in reconnected.ReadAllAsync(stoppingToken))
            {
                logger.LogInformation("The connection to NATS is restored; registering again.");
                try
                {
                    await RegisterAsync(settings, auth, stoppingToken);
                }
                catch (InvalidOperationException ex)
                {
                    logger.LogError(ex, "The master refused the worker's registration.");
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

    private AgentAuth DetectAuth()
    {
        if (!agents.Value.ByName.TryGetValue(ClaudeAgent.AgentName, out var claude))
        {
            logger.LogWarning("No agent is set up: add {Agent} to the section Agents and restart the worker. The master gives it no tasks until then.", ClaudeAgent.AgentName);
            return AgentAuth.None;
        }

        var auth = ClaudeCredentials.Detect(claude, Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (auth == AgentAuth.None)
        {
            logger.LogWarning(
                "No Claude credentials: set {ApiKey} or {Token} in Agents:claude:Environment and restart the worker. The master gives it no tasks until then.",
                ClaudeCredentials.ApiKeyVariable,
                ClaudeCredentials.TokenVariable);
        }
        else if (ClaudeCredentials.HasKeyAndToken(claude, Environment.GetEnvironmentVariable))
        {
            logger.LogWarning(
                "Both {ApiKey} and {Token} are set; the agent signs in with the API key. Remove the one not meant.",
                ClaudeCredentials.ApiKeyVariable,
                ClaudeCredentials.TokenVariable);
        }

        return auth;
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

    private async Task RegisterAsync(WorkerOptions settings, AgentAuth auth, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                var request = new RegisterRequest(
                    settings.Id,
                    Protocol.Version,
                    settings.Repositories.Keys.ToList(),
                    auth,
                    NodeVersion.Current,
                    await HeldTasksAsync(stoppingToken));
                var reply = await nats.RequestAsync(
                    Subjects.Register,
                    ProtocolJson.Serialize(request),
                    requestSerializer: NatsRawSerializer<byte[]>.Default,
                    replySerializer: NatsRawSerializer<byte[]>.Default,
                    replyOpts: new NatsSubOpts { Timeout = RegisterTimeout },
                    cancellationToken: stoppingToken);
                var result = ProtocolJson.Deserialize<RegisterReply>(reply.Data ?? []);
                if (!result.Accepted)
                {
                    throw new InvalidOperationException($"The master refused worker {settings.Id}: {result.Reason}");
                }

                logger.LogInformation("Registered with the master as {WorkerId}; Claude sign-in: {Auth}.", settings.Id, auth);
                return;
            }
            catch (NatsException ex)
            {
                logger.LogWarning("The master did not answer the registration ({Reason}); retrying.", ex.Message);
                await Task.Delay(RegisterRetryDelay, timeProvider, stoppingToken);
            }
        }
    }
}
