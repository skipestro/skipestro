using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Nats;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Master;

/// <summary>
/// Sets up the streams, answers worker registrations and consumes worker events.
/// </summary>
public sealed class MasterMessagingService(
    INatsConnection nats,
    INatsJSContext jetStream,
    InboxProcessor inboxProcessor,
    WorkerEventApplier eventHandler,
    WorkerRegistry registry,
    ILogger<MasterMessagingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await StreamTopology.EnsureStreamsAsync(jetStream, stoppingToken);
        var consumer = await StreamTopology.EnsureMasterConsumerAsync(jetStream, stoppingToken);
        logger.LogInformation("Master is listening for workers.");

        await Task.WhenAll(
            AnswerRegistrationsAsync(stoppingToken),
            EnvelopeConsumer.RunAsync(consumer, inboxProcessor, eventHandler.HandleAsync, logger, stoppingToken));
    }

    private async Task AnswerRegistrationsAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in nats.SubscribeAsync(
            Subjects.Register,
            serializer: NatsRawSerializer<byte[]>.Default,
            cancellationToken: stoppingToken))
        {
            RegisterReply reply;
            try
            {
                var request = ProtocolJson.Deserialize<RegisterRequest>(message.Data ?? []);
                reply = await registry.RegisterAsync(request, stoppingToken);
                logger.LogInformation(
                    "Worker {WorkerId} registration: {Result}.",
                    request.WorkerId,
                    reply.Accepted ? "accepted" : reply.Reason);
            }
            catch (JsonException ex)
            {
                reply = new RegisterReply(false, "Malformed registration request.");
                logger.LogWarning(ex, "Malformed registration request.");
            }

            await message.ReplyAsync(
                ProtocolJson.Serialize(reply),
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: stoppingToken);
        }
    }
}
