using AgentSwarm.Messaging.Sqlite;

namespace AgentSwarm.Messaging;

/// <summary>
/// Tables of the outbox and the inbox. Each node adds this migration to its own database,
/// so that outgoing and incoming messages share transactions with the node's state.
/// </summary>
public static class MessagingSchema
{
    public static Migration Migration { get; } = new(
        1,
        "messaging",
        """
        CREATE TABLE outbox (
            message_id     TEXT PRIMARY KEY,
            subject        TEXT NOT NULL,
            correlation_id TEXT NOT NULL,
            seq            INTEGER NOT NULL,
            type           TEXT NOT NULL,
            body           BLOB NOT NULL,
            created_at     TEXT NOT NULL,
            sent_at        TEXT,
            UNIQUE (correlation_id, seq)
        );
        CREATE INDEX outbox_unsent ON outbox (created_at) WHERE sent_at IS NULL;

        CREATE TABLE inbox (
            message_id     TEXT PRIMARY KEY,
            sender         TEXT NOT NULL,
            correlation_id TEXT NOT NULL,
            seq            INTEGER NOT NULL,
            type           TEXT NOT NULL,
            processed_at   TEXT NOT NULL
        );

        -- Highest applied seq per sender and correlation, to apply messages in order.
        CREATE TABLE inbox_cursor (
            sender         TEXT NOT NULL,
            correlation_id TEXT NOT NULL,
            last_seq       INTEGER NOT NULL,
            PRIMARY KEY (sender, correlation_id)
        );
        """);
}
