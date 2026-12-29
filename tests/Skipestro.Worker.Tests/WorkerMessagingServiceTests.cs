using System.Collections.Concurrent;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Skipestro.Contracts;
using Skipestro.Messaging;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Tests;
using Skipestro.Worker.Agents;
using Skipestro.Worker.Execution;

namespace Skipestro.Worker.Tests;

[Trait("Needs", "Docker")]
public sealed class WorkerMessagingServiceTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly TestComponents _components = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync()
    {
        _components.Dispose();
        return _nats.DisposeAsync();
    }

    [Fact]
    public async Task Worker_registers_again_when_its_connection_is_restored_and_lists_the_tasks_it_holds()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await InsertTaskAsync(db, "t1", LocalTaskStatus.Running, assignment: 3);
        await InsertTaskAsync(db, "t2", LocalTaskStatus.Releasing, assignment: 1);

        var registrations = new ConcurrentQueue<RegisterRequest>();
        await using var masterConnection = Connect();
        var answering = AnswerRegistrationsAsync(masterConnection, registrations, Ct);

        await using var workerConnection = Connect();
        var worker = Service(workerConnection, db);
        await worker.StartAsync(Ct);
        try
        {
            var first = await NextRegistrationAsync(registrations, 1);
            Assert.Equal("worker-1", first.WorkerId);
            Assert.Contains(first.Components, c => c is { Kind: WorkerComponent.PlatformKind, Ready: true } && c.Name == (OperatingSystem.IsWindows() ? "windows" : "linux"));

            // A task still being released is on its way out and not reported; the rest, with their numbers.
            Assert.Equal([new HeldAssignment("t1", 3)], first.Tasks);

            await InsertTaskAsync(db, "t3", LocalTaskStatus.Finished, assignment: 5);
            await _nats.RestartAsync(Ct);

            var second = await NextRegistrationAsync(registrations, 2);
            Assert.Equal([new HeldAssignment("t1", 3), new HeldAssignment("t3", 5)], second.Tasks);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }

        Assert.False(answering.IsFaulted);
    }

    [Fact]
    public async Task Worker_registers_again_when_a_component_changes_and_only_then()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        var registrations = new ConcurrentQueue<RegisterRequest>();
        await using var masterConnection = Connect();
        var answering = AnswerRegistrationsAsync(masterConnection, registrations, Ct);
        await using var workerConnection = Connect();
        var worker = Service(workerConnection, db);
        await worker.StartAsync(Ct);
        try
        {
            Assert.DoesNotContain((await NextRegistrationAsync(registrations, 1)).Components, c => c.Name == "gpu");
            await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            Assert.Single(registrations);

            _components.Add("gpu");

            Assert.Contains((await NextRegistrationAsync(registrations, 2)).Components, c => c is { Name: "gpu", Ready: true });
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }

        Assert.False(answering.IsFaulted);
    }

    [Fact]
    public async Task Command_of_another_protocol_is_left_and_the_worker_registers_again()
    {
        await using var db = await TestDatabase.CreateAsync([.. WorkerSchema.Migrations]);
        await InsertTaskAsync(db, "t1", LocalTaskStatus.Finished, assignment: 1);
        var registrations = new ConcurrentQueue<RegisterRequest>();
        await using var masterConnection = Connect();
        var answering = AnswerRegistrationsAsync(masterConnection, registrations, Ct);
        await using var workerConnection = Connect();
        var worker = Service(workerConnection, db);
        await worker.StartAsync(Ct);
        try
        {
            await NextRegistrationAsync(registrations, 1);
            var command = new Envelope(
                Guid.NewGuid(), "master", "t1", 1, MessageTypes.ContinueTask, Protocol.Version + 1, DateTimeOffset.UtcNow, ProtocolJson.ToElement(new ContinueTask("t1", "Go on.")));
            await new NatsPublisher(NatsServer.JetStream(masterConnection))
                .PublishAsync(Subjects.WorkerCommands("worker-1"), command.MessageId, ProtocolJson.Serialize(command), Ct);

            await NextRegistrationAsync(registrations, 2);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }

        await using var connection = await db.Database.OpenAsync(Ct);
        Assert.Equal(LocalTaskStatus.Finished, await connection.ExecuteScalarAsync<string>("SELECT status FROM local_tasks"));
        var stream = await NatsServer.JetStream(masterConnection).GetStreamAsync(Subjects.CommandsStream, cancellationToken: Ct);
        Assert.Equal(1L, (long)stream.Info.State.Messages);
        Assert.False(answering.IsFaulted);
    }

    // Pings often, so that a connection cut by the restart is noticed, and noticed in time.
    private NatsConnection Connect() => new(new NatsOpts { Url = _nats.Url, PingInterval = TimeSpan.FromSeconds(1), ReconnectWaitMin = TimeSpan.FromMilliseconds(200) });

    private static async Task<RegisterRequest> NextRegistrationAsync(ConcurrentQueue<RegisterRequest> registrations, int count)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (registrations.Count < count)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"Registration {count} never came.");
            await Task.Delay(100, Ct);
        }

        return registrations.ElementAt(count - 1);
    }

    private WorkerMessagingService Service(NatsConnection connection, TestDatabase db)
    {
        var options = Options.Create(new WorkerOptions { Id = "worker-1", HeartbeatInterval = TimeSpan.FromSeconds(1), ComponentCheckInterval = TimeSpan.FromMilliseconds(200) });
        var outbox = new Outbox("worker-1", TimeProvider.System);
        var applier = new WorkerCommandApplier(outbox, options, TimeProvider.System, NullLogger<WorkerCommandApplier>.Instance);
        return new WorkerMessagingService(
            connection,
            NatsServer.JetStream(connection),
            db.Database,
            new InboxProcessor(db.Database, new Inbox(TimeProvider.System), outbox),
            applier,
            options,
            new NoAgents(),
            _components.Checker(),
            TimeProvider.System,
            NullLogger<WorkerMessagingService>.Instance);
    }

    private sealed class NoAgents : IAgentRuntime
    {
        public IAsyncEnumerable<AgentEvent> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Plays the master: accepts each registration, once there is something for the worker to read from, and keeps it.</summary>
    private static Task AnswerRegistrationsAsync(NatsConnection connection, ConcurrentQueue<RegisterRequest> registrations, CancellationToken cancellationToken) =>
        Task.Run(
            async () =>
            {
                var jetStream = NatsServer.JetStream(connection);
                await StreamTopology.EnsureStreamsAsync(jetStream, NullLogger.Instance, cancellationToken);
                await StreamTopology.EnsureWorkerConsumerAsync(jetStream, "worker-1", NullLogger.Instance, cancellationToken);
                await foreach (var message in connection.SubscribeAsync(Subjects.AllRegistrations, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: cancellationToken))
                {
                    registrations.Enqueue(ProtocolJson.Deserialize<RegisterRequest>(message.Data ?? []));
                    await message.ReplyAsync(ProtocolJson.Serialize(new RegisterReply(true)), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: cancellationToken);
                }
            },
            cancellationToken);

    private static async Task InsertTaskAsync(TestDatabase db, string id, string status, int assignment)
    {
        await using var connection = await db.Database.OpenAsync(Ct);
        await connection.ExecuteAsync(
            """
            INSERT INTO local_tasks (task_id, repositories, title, description, status, assignment, created_at, updated_at)
            VALUES (@id, '[]', 'Fix', '', @status, @assignment, '2026-01-01', '2026-01-01')
            """,
            new { id, status, assignment });
    }
}
