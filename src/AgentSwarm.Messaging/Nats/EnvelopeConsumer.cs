using System.Text.Json;
using AgentSwarm.Contracts;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Messaging.Nats;

/// <summary>
/// Reads envelopes from a durable JetStream consumer, hands each to an <see cref="InboxProcessor"/>
/// and acknowledges it only after the handler's transaction has committed.
/// </summary>
/// <remarks>
/// With <c>ownProtocolOnly</c> it returns at the first envelope of another protocol version and leaves it, and what comes after
/// it, in the stream for a version that understands them. With <c>senderOf</c> it drops what names another sender than its subject does:
/// the server lets a node write only to its own subjects, while an envelope can say anything. A message sent to another subject than
/// it is found on is dropped too: a node may have the server deliver what is its own to anybody, as a reply.
/// </remarks>
public static class EnvelopeConsumer
{
    private static readonly TimeSpan OutOfOrderDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(5);

    public static async Task RunAsync(
        INatsJSConsumer consumer,
        InboxProcessor processor,
        EnvelopeHandler handler,
        ILogger logger,
        CancellationToken cancellationToken,
        bool ownProtocolOnly = false,
        Func<string, string?>? senderOf = null)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(processor);
        ArgumentNullException.ThrowIfNull(logger);

        await foreach (var message in consumer.ConsumeAsync(
            NatsRawSerializer<byte[]>.Default,
            cancellationToken: cancellationToken))
        {
            Envelope envelope;
            try
            {
                envelope = ProtocolJson.Deserialize<Envelope>(message.Data ?? []);
            }
            catch (JsonException ex)
            {
                logger.LogError(ex, "Dropping a message on {Subject} that is not a valid envelope.", message.Subject);
                await message.AckTerminateAsync(cancellationToken: cancellationToken);
                continue;
            }

            if (senderOf is not null && !string.Equals(senderOf(message.Subject), envelope.Sender, StringComparison.Ordinal))
            {
                logger.LogError("Dropping a {Type} on {Subject} that says it is from {Sender}.", envelope.Type, message.Subject, envelope.Sender);
                await message.AckTerminateAsync(cancellationToken: cancellationToken);
                continue;
            }

            if (envelope.Subject is not null && envelope.Subject != message.Subject)
            {
                logger.LogError("Dropping a {Type} on {Subject} that was sent to {Meant}.", envelope.Type, message.Subject, envelope.Subject);
                await message.AckTerminateAsync(cancellationToken: cancellationToken);
                continue;
            }

            if (ownProtocolOnly && envelope.ProtocolVersion != Protocol.Version)
            {
                logger.LogWarning(
                    "Left a {Type} in the stream: it speaks protocol version {Version}, not {Own}.", envelope.Type, envelope.ProtocolVersion, Protocol.Version);
                return;
            }

            try
            {
                var decision = await processor.ProcessAsync(envelope, handler, cancellationToken);
                if (decision == InboxDecision.OutOfOrder)
                {
                    logger.LogInformation(
                        "Message {MessageId} ({Type}, seq {Seq}) arrived before an earlier one; retrying it later.",
                        envelope.MessageId,
                        envelope.Type,
                        envelope.Seq);
                    await message.NakAsync(new AckOpts { NakDelay = OutOfOrderDelay }, cancellationToken);
                    continue;
                }

                await message.AckAsync(cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    ex,
                    "Handling message {MessageId} ({Type}) failed; it will be redelivered.",
                    envelope.MessageId,
                    envelope.Type);
                await message.NakAsync(new AckOpts { NakDelay = FailureDelay }, cancellationToken);
            }
        }
    }
}
