using AgentSwarm.Contracts;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentSwarm.Messaging.Tests;

public class OutboxRelayTests
{
    [Fact]
    public async Task Relay_publishes_in_write_order_and_marks_rows_sent()
    {
        await using var db = await TestDatabase.CreateAsync();
        var outbox = new Outbox("master", TimeProvider.System);
        var ids = await EnqueueAsync(db, outbox, "t1", "t2", "t1");
        var publisher = new RecordingPublisher();
        using var relay = new OutboxRelay(db.Database, publisher, outbox, TimeProvider.System, NullLogger<OutboxRelay>.Instance);

        var sent = await relay.PublishPendingAsync(TestContext.Current.CancellationToken);
        var again = await relay.PublishPendingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, sent);
        Assert.Equal(0, again);
        Assert.Equal(ids, publisher.Published.Select(p => p.MessageId));
    }

    [Fact]
    public async Task Relay_keeps_a_row_unsent_when_the_broker_fails()
    {
        await using var db = await TestDatabase.CreateAsync();
        var outbox = new Outbox("master", TimeProvider.System);
        var ids = await EnqueueAsync(db, outbox, "t1", "t1");
        var publisher = new RecordingPublisher { FailOn = ids[1] };
        using var relay = new OutboxRelay(db.Database, publisher, outbox, TimeProvider.System, NullLogger<OutboxRelay>.Instance);

        await Assert.ThrowsAsync<IOException>(() => relay.PublishPendingAsync(TestContext.Current.CancellationToken));

        await using var connection = await db.Database.OpenAsync(TestContext.Current.CancellationToken);
        var unsent = await connection.QueryAsync<string>("SELECT message_id FROM outbox WHERE sent_at IS NULL");
        Assert.Equal([ids[1].ToString()], unsent);

        publisher.FailOn = null;
        Assert.Equal(1, await relay.PublishPendingAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<List<Guid>> EnqueueAsync(TestDatabase db, Outbox outbox, params string[] correlations)
    {
        await using var connection = await db.Database.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var ids = new List<Guid>();
        foreach (var correlation in correlations)
        {
            var envelope = await outbox.EnqueueAsync(
                transaction,
                $"swarm.evt.w.{correlation}",
                MessageTypes.TaskProgress,
                correlation,
                new TaskProgress(correlation, ProgressKind.Started));
            ids.Add(envelope.MessageId);
        }

        await transaction.CommitAsync();
        return ids;
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<(string Subject, Guid MessageId)> Published { get; } = [];

        public Guid? FailOn { get; set; }

        public Task PublishAsync(string subject, Guid messageId, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            if (messageId == FailOn)
            {
                throw new IOException("broker unavailable");
            }

            Published.Add((subject, messageId));
            return Task.CompletedTask;
        }
    }
}
