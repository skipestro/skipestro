using System.Text.Json;

namespace AgentSwarm.Contracts;

/// <summary>
/// Wrapper around every message exchanged between the master and the workers.
/// </summary>
/// <param name="MessageId">Unique id; also sent as the Nats-Msg-Id header for JetStream deduplication.</param>
/// <param name="Sender">Id of the node that produced the message.</param>
/// <param name="CorrelationId">Task the message belongs to.</param>
/// <param name="Seq">Position of the message among those from one sender for one correlation, starting at 1.</param>
/// <param name="Type">One of <see cref="MessageTypes"/>.</param>
/// <param name="ProtocolVersion">Version of the protocol the sender speaks.</param>
/// <param name="CreatedAt">When the sender created the message.</param>
/// <param name="Payload">Type-specific body.</param>
/// <param name="Subject">The subject it was sent to, so that a copy that turns up on another one is known for what it is.</param>
public sealed record Envelope(
    Guid MessageId,
    string Sender,
    string CorrelationId,
    long Seq,
    string Type,
    int ProtocolVersion,
    DateTimeOffset CreatedAt,
    JsonElement Payload,
    string? Subject = null)
{
    public T PayloadAs<T>() =>
        Payload.Deserialize<T>(ProtocolJson.Options)
        ?? throw new InvalidOperationException($"Message {MessageId} of type {Type} has an empty payload.");
}
