using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Skipestro.Contracts;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Messaging.Tests;

[Trait("Needs", "Docker")]
public sealed class NatsMessagingTests(NatsServer nats) : IClassFixture<NatsServer>
{
    private static readonly Migration Notes = new(100, "notes", "CREATE TABLE notes (text TEXT NOT NULL);");

    [Fact]
    public async Task Consumer_is_made_although_the_server_leaves_the_first_requests_unanswered()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NatsConnection(new NatsOpts
        {
            Url = nats.Url,
            RequestTimeout = TimeSpan.FromMilliseconds(500),
        });
        var jetStream = NatsServer.JetStream(connection);
        await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, ct);

        await nats.PauseAsync(ct);
        var consumer = StreamTopology.EnsureWorkerConsumerAsync(jetStream, "early-worker", NullLogger.Instance, ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        Assert.False(consumer.IsCompleted, consumer.Exception?.ToString());
        await nats.UnpauseAsync(ct);

        Assert.Equal("worker-early-worker", (await consumer.WaitAsync(TimeSpan.FromSeconds(20), ct)).Info.Name);
    }

    [Fact]
    public async Task Same_message_id_is_stored_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = nats.Connect();
        var jetStream = NatsServer.JetStream(connection);
        await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, ct);
        var publisher = new NatsPublisher(jetStream);
        var subject = Subjects.TaskEvents("dedup-worker", "t1");
        var id = Guid.NewGuid();

        // Other tests write to the same stream.
        var before = (await jetStream.GetStreamAsync(Subjects.EventsStream, cancellationToken: ct)).Info.State.Messages;
        await publisher.PublishAsync(subject, id, new byte[] { 1 }, ct);
        await publisher.PublishAsync(subject, id, new byte[] { 1 }, ct);

        var stream = await jetStream.GetStreamAsync(Subjects.EventsStream, cancellationToken: ct);
        Assert.Equal(before + 1, stream.Info.State.Messages);
    }

    [Fact]
    public async Task Envelope_travels_from_outbox_to_inbox_and_a_republish_is_skipped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = nats.Connect();
        var jetStream = NatsServer.JetStream(connection);
        await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, ct);
        var consumer = await StreamTopology.EnsureWorkerConsumerAsync(jetStream, "relay-worker", NullLogger.Instance, ct);

        await using var masterDb = await TestDatabase.CreateAsync();
        await using var workerDb = await TestDatabase.CreateAsync(Notes);
        var masterOutbox = new Outbox("master", TimeProvider.System);
        var publisher = new NatsPublisher(jetStream);
        using var relay = new OutboxRelay(masterDb.Database, publisher, masterOutbox, TimeProvider.System, NullLogger<OutboxRelay>.Instance);

        Envelope sent;
        await using (var db = await masterDb.Database.OpenAsync(ct))
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            sent = await masterOutbox.EnqueueAsync(
                tx,
                Subjects.WorkerCommands("relay-worker"),
                MessageTypes.CancelTask,
                "t1",
                new CancelTask("t1"));
            await tx.CommitAsync(ct);
        }

        await relay.PublishPendingAsync(ct);

        // The same envelope published again under a new broker id, as after the dedup window.
        await publisher.PublishAsync(Subjects.WorkerCommands("relay-worker"), Guid.NewGuid(), ProtocolJson.Serialize(sent), ct);

        var processor = new InboxProcessor(workerDb.Database, new Inbox(TimeProvider.System), new Outbox("relay-worker", TimeProvider.System));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var applied = 0;
        var run = EnvelopeConsumer.RunAsync(
            consumer,
            processor,
            async (envelope, tx, token) =>
            {
                await tx.Connection!.ExecuteAsync("INSERT INTO notes (text) VALUES (@t)", new { t = envelope.Type }, tx);
                Interlocked.Increment(ref applied);
            },
            NullLogger.Instance,
            stop.Token);

        await WaitUntilAsync(async () => await CountNotesAsync(workerDb.Database) == 1 && await PendingAsync(jetStream) == 0, ct);
        await stop.CancelAsync();
        await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), ct));

        Assert.Equal(1, applied);
        Assert.Equal(1, await CountNotesAsync(workerDb.Database));
    }

    [Fact]
    public async Task Event_in_the_name_of_another_worker_or_sent_elsewhere_is_dropped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = nats.Connect();
        var jetStream = NatsServer.JetStream(connection);
        await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, ct);
        await using var db = await TestDatabase.CreateAsync(Notes);
        var publisher = new NatsPublisher(jetStream);
        foreach (var (subject, sender, meant) in ((string, string, string)[])[("liar", "victim", "liar"), ("victim", "victim", "moved"), ("victim", "victim", "victim")])
        {
            var sent = new Envelope(
                Guid.NewGuid(), sender, "names", 1, MessageTypes.TaskProgress, Protocol.Version, DateTimeOffset.UtcNow,
                ProtocolJson.ToElement(new TaskProgress("names", ProgressKind.SessionStarted, $"{subject} {meant}")),
                Subjects.TaskEvents(meant, "names"));
            await publisher.PublishAsync(Subjects.TaskEvents(subject, "names"), sent.MessageId, ProtocolJson.Serialize(sent), ct);
        }

        var consumer = await StreamTopology.EnsureMasterConsumerAsync(jetStream, NullLogger.Instance, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = EnvelopeConsumer.RunAsync(
            consumer,
            new InboxProcessor(db.Database, new Inbox(TimeProvider.System), new Outbox("master", TimeProvider.System)),
            (envelope, tx, _) => tx.Connection!.ExecuteAsync("INSERT INTO notes (text) VALUES (@t)", new { t = envelope.Payload.ToString() }, tx),
            NullLogger.Instance,
            stop.Token,
            senderOf: Subjects.EventSender);
        await WaitUntilAsync(async () => await CountNotesAsync(db.Database) == 1, ct);
        await stop.CancelAsync();
        await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5), ct));

        await using var read = await db.Database.OpenAsync(ct);
        Assert.Contains("victim victim", Assert.Single(await read.QueryAsync<string>("SELECT text FROM notes")), StringComparison.Ordinal);
    }

    private static async Task<long> PendingAsync(NATS.Client.JetStream.NatsJSContext jetStream)
    {
        var stream = await jetStream.GetStreamAsync(Subjects.CommandsStream);
        return stream.Info.State.Messages;
    }

    private static async Task<long> CountNotesAsync(SqliteDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM notes");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in 20 s.");
            }

            await Task.Delay(100, ct);
        }
    }
}
