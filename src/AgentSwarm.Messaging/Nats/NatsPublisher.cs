using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSwarm.Messaging.Nats;

/// <summary>
/// Publishes to JetStream with the message id as Nats-Msg-Id, so the server drops a
/// copy that arrives within the stream's duplicate window.
/// </summary>
public sealed class NatsPublisher(INatsJSContext jetStream) : IMessagePublisher
{
    public async Task PublishAsync(
        string subject,
        Guid messageId,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        var ack = await jetStream.PublishAsync(
            subject,
            body.ToArray(),
            serializer: NatsRawSerializer<byte[]>.Default,
            opts: new NatsJSPubOpts { MsgId = messageId.ToString() },
            cancellationToken: cancellationToken);

        // A duplicate means the server already holds this message: for a republish
        // from the outbox that is success, not an error.
        if (!ack.Duplicate)
        {
            ack.EnsureSuccess();
        }
    }
}
