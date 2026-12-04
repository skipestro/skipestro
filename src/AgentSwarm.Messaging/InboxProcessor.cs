using System.Data;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;

namespace AgentSwarm.Messaging;

/// <summary>
/// Applies the effect of one incoming message inside the caller's transaction. The handler
/// may also enqueue outgoing messages in the same transaction.
/// </summary>
public delegate Task EnvelopeHandler(Envelope envelope, IDbTransaction transaction, CancellationToken cancellationToken);

/// <summary>
/// Runs a handler for an incoming message at most once and in order: the inbox check, the
/// handler's writes and the inbox record share one transaction.
/// </summary>
public sealed class InboxProcessor(SqliteDatabase database, Inbox inbox, Outbox outbox)
{
    public async Task<InboxDecision> ProcessAsync(
        Envelope envelope,
        EnvelopeHandler handler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(handler);

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var decision = await Inbox.CheckAsync(transaction, envelope);
        if (decision != InboxDecision.Apply)
        {
            return decision;
        }

        await handler(envelope, transaction, cancellationToken);
        await inbox.MarkAppliedAsync(transaction, envelope);
        await transaction.CommitAsync(cancellationToken);

        outbox.NotifyEnqueued();
        return decision;
    }
}
