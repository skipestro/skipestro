using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using NATS.Client.Core;

namespace AgentSwarm.Master.Updates;

/// <summary>Offers the worker's build that came with the master and answers the workers that ask for one.</summary>
public sealed class WorkerUpdateService(
    INatsConnection nats,
    ReleaseStore store,
    WorkerRelease release,
    WorkerUpdates updates,
    ILogger<WorkerUpdateService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(PublishTimeout);
                await release.PublishAsync(store, NodeVersion.Current, limit.Token);
                await updates.ForgetOthersAsync(stoppingToken);
                break;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not hand the worker's build to NATS ({Reason}); trying again.", ex.Message);
                await Task.Delay(RetryDelay, stoppingToken);
            }
        }

        await foreach (var message in nats.SubscribeAsync(
            Subjects.Update, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: stoppingToken))
        {
            try
            {
                var request = ProtocolJson.Deserialize<UpdateRequest>(message.Data ?? []);
                var reply = await updates.AnswerAsync(request, stoppingToken);
                await message.ReplyAsync(ProtocolJson.Serialize(reply), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // The worker asks again.
                logger.LogWarning(ex, "Could not answer a worker that asked for an update{Malformed}.", ex is JsonException ? ": malformed request" : "");
            }
        }
    }
}
