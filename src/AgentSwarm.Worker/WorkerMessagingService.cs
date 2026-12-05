using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Nats;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Execution;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Worker;

/// <summary>
/// Registers the worker with the master, then consumes its commands.
/// </summary>
public sealed class WorkerMessagingService(
    INatsConnection nats,
    INatsJSContext jetStream,
    InboxProcessor inboxProcessor,
    WorkerCommandApplier commandApplier,
    IOptions<WorkerOptions> options,
    IOptions<SidecarOptions> sidecar,
    TimeProvider timeProvider,
    ILogger<WorkerMessagingService> logger) : BackgroundService
{
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RegisterRetryDelay = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        await StreamTopology.EnsureStreamsAsync(jetStream, stoppingToken);
        await RegisterAsync(settings, stoppingToken);

        var consumer = await StreamTopology.EnsureWorkerConsumerAsync(jetStream, settings.Id, stoppingToken);
        logger.LogInformation("Worker {WorkerId} is waiting for tasks.", settings.Id);
        await EnvelopeConsumer.RunAsync(consumer, inboxProcessor, commandApplier.HandleAsync, logger, stoppingToken);
    }

    private async Task RegisterAsync(WorkerOptions settings, CancellationToken stoppingToken)
    {
        var auth = AgentCredentials.Detect(sidecar.Value, Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (auth == AgentAuth.None)
        {
            logger.LogWarning(
                "No Claude credentials: set {ApiKey} or {Token} in Sidecar:Environment and restart the worker. The master gives it no tasks until then.",
                AgentCredentials.ApiKeyVariable,
                AgentCredentials.TokenVariable);
        }
        else if (AgentCredentials.HasKeyAndToken(sidecar.Value, Environment.GetEnvironmentVariable))
        {
            logger.LogWarning(
                "Both {ApiKey} and {Token} are set; the agent signs in with the API key. Remove the one not meant.",
                AgentCredentials.ApiKeyVariable,
                AgentCredentials.TokenVariable);
        }

        var request = new RegisterRequest(settings.Id, Protocol.Version, settings.Slots, settings.Repositories.Keys.ToList(), auth);
        while (true)
        {
            try
            {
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
