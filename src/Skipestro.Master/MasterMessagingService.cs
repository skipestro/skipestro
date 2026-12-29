using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Skipestro.Contracts;
using Skipestro.Master.Events;
using Skipestro.Master.Forges;
using Skipestro.Master.Workers;
using Skipestro.Messaging;
using Skipestro.Messaging.Nats;

namespace Skipestro.Master;

/// <summary>
/// Sets up the streams, answers worker registrations, notes worker heartbeats and consumes worker events.
/// </summary>
public sealed class MasterMessagingService(
    INatsConnection nats,
    INatsJSContext jetStream,
    InboxProcessor inboxProcessor,
    WorkerEventApplier eventHandler,
    WorkerRegistry registry,
    WorkerReconciler reconciler,
    GitSignIns signIns,
    AgentDrafts drafts,
    ILogger<MasterMessagingService> logger) : BackgroundService
{
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Shorter than a worker waits for the answer.</summary>
    private static readonly TimeSpan GitSignInTimeout = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ConnectAsync(stoppingToken);
        await StreamTopology.EnsureStreamsAsync(jetStream, logger, stoppingToken);
        var consumer = await StreamTopology.EnsureMasterConsumerAsync(jetStream, logger, stoppingToken);
        logger.LogInformation("Master is listening for workers.");

        await Task.WhenAll(
            AnswerRegistrationsAsync(stoppingToken),
            AnswerChecksAsync(stoppingToken),
            AnswerGitSignInsAsync(stoppingToken),
            RecordHeartbeatsAsync(stoppingToken),
            FollowDraftsAsync(stoppingToken),
            EnvelopeConsumer.RunAsync(consumer, inboxProcessor, eventHandler.HandleAsync, logger, stoppingToken, senderOf: Subjects.EventSender));
    }

    /// <summary>
    /// Notes each heartbeat against the worker its subject names, which the worker's permissions tie to it; the
    /// payload is not needed for that. A failure to write one is logged, and the next heartbeat tries again.
    /// </summary>
    private async Task RecordHeartbeatsAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in nats.SubscribeAsync(
            Subjects.AllHeartbeats,
            serializer: NatsRawSerializer<byte[]>.Default,
            cancellationToken: stoppingToken))
        {
            if (Subjects.HeartbeatSender(message.Subject) is not { } workerId)
            {
                continue;
            }

            try
            {
                if (!await registry.RecordHeartbeatAsync(workerId, stoppingToken))
                {
                    logger.LogDebug("Heartbeat from {WorkerId}, which is not registered, ignored.", workerId);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not record the heartbeat of worker {WorkerId}.", workerId);
            }
        }
    }

    /// <summary>Keeps up with what agents are writing. Whose agent it is the subject tells, as for a heartbeat.</summary>
    private async Task FollowDraftsAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in nats.SubscribeAsync(
            Subjects.AllDrafts,
            serializer: NatsRawSerializer<byte[]>.Default,
            cancellationToken: stoppingToken))
        {
            if (Subjects.DraftSender(message.Subject) is not { } workerId)
            {
                continue;
            }

            try
            {
                drafts.Set(workerId, ProtocolJson.Deserialize<MessageDraft>(message.Data ?? []));
            }
            catch (JsonException)
            {
                logger.LogDebug("Malformed draft from {WorkerId} ignored.", workerId);
            }
        }
    }

    /// <summary>Tells versions of the worker that are only being tried whether they would be taken in.</summary>
    private async Task AnswerChecksAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in nats.SubscribeAsync(
            Subjects.AllChecks,
            serializer: NatsRawSerializer<byte[]>.Default,
            cancellationToken: stoppingToken))
        {
            RegisterReply reply;
            try
            {
                var request = ProtocolJson.Deserialize<CheckRequest>(message.Data ?? []);
                reply = Mismatch(message.Subject, request.WorkerId) ?? WorkerRegistry.Judge(request.WorkerId, request.ProtocolVersion);
                logger.LogInformation("Version {Version} on trial for worker {WorkerId}: {Result}.", request.Version, request.WorkerId, reply.Accepted ? "accepted" : reply.Reason);
            }
            catch (JsonException)
            {
                reply = new RegisterReply(false, "Malformed request.");
            }

            await AnswerAsync(message, reply, stoppingToken);
        }
    }

    /// <summary>Answers workers whose git is about to sign in, several at once: a forge that is slow for one is not to keep the others waiting.</summary>
    private Task AnswerGitSignInsAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(
            nats.SubscribeAsync(Subjects.AllGitSignIns, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = stoppingToken },
            AnswerGitSignInAsync);

    /// <summary>NATS does not check where a client has its answers sent, so one that names another place than its own inbox gets none.</summary>
    private async ValueTask AnswerGitSignInAsync(NatsMsg<byte[]> message, CancellationToken stoppingToken)
    {
        if (Subjects.RequestSender(message.Subject) is not { } workerId || message.ReplyTo?.StartsWith($"{Subjects.WorkerInbox(workerId)}.", StringComparison.Ordinal) != true)
        {
            logger.LogWarning("A request on {Subject} wants its answer elsewhere than in the worker's inbox; dropped.", message.Subject);
            return;
        }

        GitSignInReply reply;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(GitSignInTimeout);
        try
        {
            reply = await signIns.GiveAsync(workerId, ProtocolJson.Deserialize<GitSignInRequest>(message.Data ?? []), timeout.Token);
        }
        catch (JsonException)
        {
            reply = new GitSignInReply(Refusal: "Malformed request.");
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("The forge did not answer in time when worker {WorkerId} asked for a token.", workerId);
            reply = new GitSignInReply(Unavailable: "The forge did not answer in time.");
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not answer worker {WorkerId}, whose git is to sign in.", workerId);
            reply = new GitSignInReply(Unavailable: "The master failed to look it up.");
        }

        await message.ReplyAsync(ProtocolJson.Serialize(reply), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: stoppingToken);
    }

    /// <summary>
    /// Connects, however long it takes. NATS refuses a good key too while it reads anew who may connect, which the master has it do just
    /// as it starts. Once connected, the client sees to it by itself.
    /// </summary>
    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await nats.ConnectAsync().AsTask().WaitAsync(cancellationToken);
                return;
            }
            catch (NatsException ex)
            {
                logger.LogWarning("NATS did not let the master in ({Reason}); trying again.", ex.GetBaseException().Message);
                await Task.Delay(ConnectRetryDelay, cancellationToken);
            }
        }
    }

    private static async Task AnswerAsync(NatsMsg<byte[]> message, RegisterReply reply, CancellationToken cancellationToken)
    {
        // Replying to who left no address throws, and would end the master.
        if (!string.IsNullOrEmpty(message.ReplyTo))
        {
            await message.ReplyAsync(ProtocolJson.Serialize(reply), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: cancellationToken);
        }
    }

    /// <summary>Refuses a request in another worker's name: the server lets a worker ask only on its own subjects.</summary>
    private static RegisterReply? Mismatch(string subject, string workerId) =>
        string.Equals(Subjects.RequestSender(subject), workerId, StringComparison.Ordinal)
            ? null
            : new RegisterReply(false, $"'{workerId}' cannot be registered on {subject}.");

    private async Task AnswerRegistrationsAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in nats.SubscribeAsync(
            Subjects.AllRegistrations,
            serializer: NatsRawSerializer<byte[]>.Default,
            cancellationToken: stoppingToken))
        {
            RegisterReply reply;
            try
            {
                var request = ProtocolJson.Deserialize<RegisterRequest>(message.Data ?? []);
                reply = Mismatch(message.Subject, request.WorkerId) ?? await registry.RegisterAsync(request, stoppingToken);
                if (reply.Accepted)
                {
                    // Before the reply, after which the worker reads from it.
                    await StreamTopology.EnsureWorkerConsumerAsync(jetStream, request.WorkerId, logger, stoppingToken);
                    try
                    {
                        await reconciler.ReconcileAsync(request.WorkerId, request.Tasks ?? [], stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        // The worker is registered all the same; its next registration compares again.
                        logger.LogError(ex, "Could not reconcile the tasks of worker {WorkerId}.", request.WorkerId);
                    }
                }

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

            await AnswerAsync(message, reply, stoppingToken);
        }
    }
}
