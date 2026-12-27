using System.Data;
using AgentSwarm.Contracts;
using Dapper;

namespace AgentSwarm.Messaging;

/// <summary>
/// Writes outgoing messages into the outbox table, inside the caller's transaction,
/// so a message is stored if and only if the state change it announces is.
/// </summary>
public sealed class Outbox(string senderId, TimeProvider timeProvider)
{
    public string SenderId { get; } = senderId;

    /// <summary>Signalled after a message is enqueued, so the relay can publish without waiting for its next poll.</summary>
    public event Action? Enqueued;

    public async Task<Envelope> EnqueueAsync<T>(
        IDbTransaction transaction,
        string subject,
        string type,
        string correlationId,
        T payload)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection
            ?? throw new ArgumentException("The transaction has no connection.", nameof(transaction));

        var seq = await connection.ExecuteScalarAsync<long>(
            "SELECT COALESCE(MAX(seq), 0) + 1 FROM outbox WHERE correlation_id = @correlationId",
            new { correlationId },
            transaction);

        var envelope = new Envelope(
            Guid.NewGuid(),
            SenderId,
            correlationId,
            seq,
            type,
            Protocol.Version,
            timeProvider.GetUtcNow(),
            ProtocolJson.ToElement(payload),
            subject);

        await connection.ExecuteAsync(
            """
            INSERT INTO outbox (message_id, subject, correlation_id, seq, type, body, created_at)
            VALUES (@MessageId, @Subject, @CorrelationId, @Seq, @Type, @Body, @CreatedAt)
            """,
            new
            {
                MessageId = envelope.MessageId.ToString(),
                Subject = subject,
                CorrelationId = correlationId,
                Seq = seq,
                Type = type,
                Body = ProtocolJson.Serialize(envelope),
                CreatedAt = envelope.CreatedAt.ToString("O"),
            },
            transaction);

        return envelope;
    }

    /// <summary>Tells the relay that messages are waiting; call after the transaction commits.</summary>
    public void NotifyEnqueued() => Enqueued?.Invoke();
}
