using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Messaging.Tests;

public class OutboxInboxTests
{
    private static readonly Migration Notes = new(100, "notes", "CREATE TABLE notes (text TEXT NOT NULL);");

    [Fact]
    public async Task Outbox_numbers_messages_per_correlation()
    {
        await using var db = await TestDatabase.CreateAsync();
        var outbox = new Outbox("master", TimeProvider.System);

        await using var connection = await db.Database.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var a1 = await outbox.EnqueueAsync(transaction, "s", MessageTypes.AssignTask, "task-a", new CancelTask("task-a"));
        var b1 = await outbox.EnqueueAsync(transaction, "s", MessageTypes.AssignTask, "task-b", new CancelTask("task-b"));
        var a2 = await outbox.EnqueueAsync(transaction, "s", MessageTypes.CancelTask, "task-a", new CancelTask("task-a"));
        await transaction.CommitAsync(TestContext.Current.CancellationToken);

        Assert.Equal([1L, 1L, 2L], [a1.Seq, b1.Seq, a2.Seq]);
        Assert.Equal("master", a1.Sender);
    }

    [Fact]
    public async Task Outbox_row_is_rolled_back_with_the_transaction()
    {
        await using var db = await TestDatabase.CreateAsync();
        var outbox = new Outbox("master", TimeProvider.System);

        await using var connection = await db.Database.OpenAsync(TestContext.Current.CancellationToken);
        await using (var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await outbox.EnqueueAsync(transaction, "s", MessageTypes.CancelTask, "t", new CancelTask("t"));
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM outbox"));
    }

    [Fact]
    public async Task Processor_applies_once_and_skips_a_redelivery()
    {
        await using var db = await TestDatabase.CreateAsync(Notes);
        var processor = new InboxProcessor(db.Database, new Inbox(TimeProvider.System), new Outbox("m", TimeProvider.System));
        var envelope = Envelope("worker-a", "t1", 1);

        var first = await processor.ProcessAsync(envelope, AddNote, TestContext.Current.CancellationToken);
        var second = await processor.ProcessAsync(envelope, AddNote, TestContext.Current.CancellationToken);

        Assert.Equal(InboxDecision.Apply, first);
        Assert.Equal(InboxDecision.Duplicate, second);
        Assert.Equal(1, await CountNotesAsync(db.Database));
    }

    [Fact]
    public async Task Processor_holds_a_message_until_the_earlier_one_is_applied()
    {
        await using var db = await TestDatabase.CreateAsync(Notes);
        var processor = new InboxProcessor(db.Database, new Inbox(TimeProvider.System), new Outbox("m", TimeProvider.System));
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(InboxDecision.OutOfOrder, await processor.ProcessAsync(Envelope("w", "t1", 2), AddNote, ct));
        Assert.Equal(InboxDecision.Apply, await processor.ProcessAsync(Envelope("w", "t1", 1), AddNote, ct));
        Assert.Equal(InboxDecision.Apply, await processor.ProcessAsync(Envelope("w", "t1", 2), AddNote, ct));

        // Another sender and another correlation have their own sequences.
        Assert.Equal(InboxDecision.Apply, await processor.ProcessAsync(Envelope("other", "t1", 1), AddNote, ct));
        Assert.Equal(InboxDecision.Apply, await processor.ProcessAsync(Envelope("w", "t2", 1), AddNote, ct));
        Assert.Equal(4, await CountNotesAsync(db.Database));
    }

    [Fact]
    public async Task Failing_handler_leaves_no_trace_so_the_message_can_be_retried()
    {
        await using var db = await TestDatabase.CreateAsync(Notes);
        var processor = new InboxProcessor(db.Database, new Inbox(TimeProvider.System), new Outbox("m", TimeProvider.System));
        var envelope = Envelope("w", "t1", 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(
            envelope,
            async (e, tx, ct) =>
            {
                await AddNote(e, tx, ct);
                throw new InvalidOperationException("boom");
            },
            TestContext.Current.CancellationToken));

        Assert.Equal(0, await CountNotesAsync(db.Database));
        Assert.Equal(
            InboxDecision.Apply,
            await processor.ProcessAsync(envelope, AddNote, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Migrations_are_applied_once()
    {
        await using var db = await TestDatabase.CreateAsync(Notes);

        await SchemaMigrator.MigrateAsync(db.Database, [MessagingSchema.Migration, Notes], TestContext.Current.CancellationToken);

        await using var connection = await db.Database.OpenAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM schema_migrations"));
    }

    private static Envelope Envelope(string sender, string correlation, long seq) => new(
        Guid.NewGuid(),
        sender,
        correlation,
        seq,
        MessageTypes.TaskProgress,
        Protocol.Version,
        DateTimeOffset.UtcNow,
        ProtocolJson.ToElement(new TaskProgress(correlation, ProgressKind.Started)));

    private static Task AddNote(Envelope envelope, System.Data.IDbTransaction transaction, CancellationToken ct) =>
        transaction.Connection!.ExecuteAsync(
            "INSERT INTO notes (text) VALUES (@text)",
            new { text = $"{envelope.Sender}/{envelope.CorrelationId}/{envelope.Seq}" },
            transaction);

    private static async Task<long> CountNotesAsync(SqliteDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM notes");
    }
}
