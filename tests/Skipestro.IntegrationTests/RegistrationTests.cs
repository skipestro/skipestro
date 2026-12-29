using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using NATS.Client.Core;
using Skipestro.Contracts;
using Skipestro.Master;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Tests;

namespace Skipestro.IntegrationTests;

/// <summary>What the master answers to registrations over NATS.</summary>
[Trait("Needs", "Docker")]
public sealed class RegistrationTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("registration").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await _nats.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Worker_is_taken_in_only_under_its_own_name_and_finds_its_consumer()
    {
        await using var master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_folder, "master.db"),
            });
        });
        await master.StartAsync(Ct);
        try
        {
            await using var worker = _nats.Connect();

            Assert.False((await AskAsync(worker, Subjects.Registration("w1"), new RegisterRequest("w2", Protocol.Version, [], []))).Accepted);
            Assert.False((await AskAsync(worker, Subjects.Check("w1"), new CheckRequest("w2", Protocol.Version, "1.0.0"))).Accepted);
            using var http = master.GetApiClient();
            Assert.Equal("[]", await http.GetStringAsync("/workers", Ct));

            Assert.True((await AskAsync(worker, Subjects.Registration("w1"), new RegisterRequest("w1", Protocol.Version, [], []))).Accepted);
            var consumer = await NatsServer.JetStream(worker).GetConsumerAsync(Subjects.CommandsStream, StreamTopology.WorkerConsumer("w1"), Ct);
            Assert.Equal(Subjects.WorkerCommands("w1"), consumer.Info.Config.FilterSubject);
        }
        finally
        {
            await master.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<RegisterReply> AskAsync<T>(NatsConnection worker, string subject, T request)
    {
        // The master may only just be starting to listen.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var reply = await worker.RequestAsync(
                    subject,
                    ProtocolJson.Serialize(request),
                    requestSerializer: NatsRawSerializer<byte[]>.Default,
                    replySerializer: NatsRawSerializer<byte[]>.Default,
                    cancellationToken: Ct);
                return ProtocolJson.Deserialize<RegisterReply>(reply.Data ?? []);
            }
            catch (NatsNoRespondersException) when (attempt < 100)
            {
                await Task.Delay(100, Ct);
            }
        }
    }
}
