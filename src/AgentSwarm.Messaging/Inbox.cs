using System.Data;
using AgentSwarm.Contracts;
using Dapper;

namespace AgentSwarm.Messaging;

/// <summary>What the receiver must do with an incoming message.</summary>
public enum InboxDecision
{
    /// <summary>New and next in order: apply it.</summary>
    Apply,

    /// <summary>Already applied: acknowledge and skip.</summary>
    Duplicate,

    /// <summary>An earlier message from the same sender for the same correlation is missing: retry later.</summary>
    OutOfOrder,
}

/// <summary>
/// Makes message handling idempotent and ordered per sender and correlation. Both calls
/// run inside the transaction that applies the message's effect.
/// </summary>
public sealed class Inbox(TimeProvider timeProvider)
{
    public static async Task<InboxDecision> CheckAsync(IDbTransaction transaction, Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(envelope);
        var connection = Connection(transaction);

        var seen = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM inbox WHERE message_id = @id",
            new { id = envelope.MessageId.ToString() },
            transaction);
        if (seen > 0)
        {
            return InboxDecision.Duplicate;
        }

        var lastSeq = await connection.ExecuteScalarAsync<long?>(
            "SELECT last_seq FROM inbox_cursor WHERE sender = @Sender AND correlation_id = @CorrelationId",
            new { envelope.Sender, envelope.CorrelationId },
            transaction) ?? 0;

        if (envelope.Seq <= lastSeq)
        {
            // Same position already taken by another message id: a republish after the
            // dedup window would carry the same id, so this is a stale copy.
            return InboxDecision.Duplicate;
        }

        return envelope.Seq == lastSeq + 1 ? InboxDecision.Apply : InboxDecision.OutOfOrder;
    }

    public async Task MarkAppliedAsync(IDbTransaction transaction, Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(envelope);
        var connection = Connection(transaction);

        await connection.ExecuteAsync(
            """
            INSERT INTO inbox (message_id, sender, correlation_id, seq, type, processed_at)
            VALUES (@MessageId, @Sender, @CorrelationId, @Seq, @Type, @ProcessedAt)
            """,
            new
            {
                MessageId = envelope.MessageId.ToString(),
                envelope.Sender,
                envelope.CorrelationId,
                envelope.Seq,
                envelope.Type,
                ProcessedAt = timeProvider.GetUtcNow().ToString("O"),
            },
            transaction);

        await connection.ExecuteAsync(
            """
            INSERT INTO inbox_cursor (sender, correlation_id, last_seq) VALUES (@Sender, @CorrelationId, @Seq)
            ON CONFLICT (sender, correlation_id) DO UPDATE SET last_seq = excluded.last_seq
            """,
            new { envelope.Sender, envelope.CorrelationId, envelope.Seq },
            transaction);
    }

    private static IDbConnection Connection(IDbTransaction transaction) =>
        transaction.Connection ?? throw new ArgumentException("The transaction has no connection.", nameof(transaction));
}
