using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Skipestro.Cli;
using Skipestro.Cli.Components;
using Skipestro.Contracts;
using Skipestro.Master;
using Skipestro.Master.Nats;
using Skipestro.Master.Tunnels;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Releases;
using Skipestro.Messaging.Tests;
using Skipestro.Worker;
using Skipestro.Worker.Workspaces;

namespace Skipestro.IntegrationTests;

/// <summary>What NATS lets each node do with the file the master writes, on a server that asks for keys.</summary>
[Trait("Needs", "Docker")]
public sealed class NatsAccessTests : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nats-access").FullName;
    private NatsServer _nats = null!;
    private NatsAccess _access = null!;
    private WebApplication _master = null!;
    private HttpClient _http = null!;

    /// <summary>A client that may not answer the server waits forever.</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string AccessFile => Path.Combine(_folder, "nats", "access.conf");

    private string ComponentsKey => Path.Combine(_folder, "nats-components.key");

    public async ValueTask InitializeAsync()
    {
        var database = Path.Combine(_folder, "master.db");
        _access = new NatsAccess(Options.Create(new MasterOptions { DatabasePath = database, NatsAccess = new NatsAccessOptions { File = AccessFile } }));
        _access.Prepare();
        _nats = new NatsServer { Access = await ReadAccessAsync() };
        await _nats.InitializeAsync();
        await StartMasterAsync();
    }

    private async Task StartMasterAsync()
    {
        _master = MasterApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Master:NatsUrl"] = _nats.Url,
                ["Master:DatabasePath"] = Path.Combine(_folder, "master.db"),
                ["Master:NatsAccess:File"] = AccessFile,
            });
        });
        await _master.StartAsync(Ct);
        _http = _master.GetApiClient();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _master.StopAsync(CancellationToken.None);
        await _master.DisposeAsync();
        await _nats.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Nobody_gets_in_without_a_key_and_a_worker_from_when_it_is_added_until_it_is_removed()
    {
        await using var anonymous = _nats.Connect();
        await Assert.ThrowsAsync<NatsException>(async () => await anonymous.ConnectAsync());

        // It keeps trying, as a worker does that was started too early.
        await using var worker = Worker("w1");
        await Assert.ThrowsAsync<NatsException>(async () => await worker.ConnectAsync());

        await LetInAsync("w1");
        Assert.True((await RegisterAsync(worker, "w1")).Accepted);

        using var removed = await _http.DeleteAsync("/tunnels/w1", Ct);
        await WaitForAsync(async () => !(await ReadAccessAsync()).Contains(Key("w1").PublicKey, StringComparison.Ordinal));
        await ReloadAsync();
        await WaitForAsync(() => Task.FromResult(worker.ConnectionState != NatsConnectionState.Open));
        await using var again = Worker("w1");
        await Assert.ThrowsAsync<NatsException>(async () => await again.ConnectAsync());
    }

    [Fact]
    public async Task Master_that_is_refused_as_it_starts_tries_again()
    {
        _http.Dispose();
        await _master.StopAsync(Ct);
        await _master.DisposeAsync();
        var access = await ReadAccessAsync();
        await _nats.SetAccessAsync(access.Replace(_access.Master!.PublicKey, Key("nobody").PublicKey, StringComparison.Ordinal), Ct);
        await using (var system = new NatsConnection(_access.System.SignIn(new NatsOpts { Url = _nats.Url })))
        {
            await system.ConnectAsync();
            await system.RequestAsync<string, string>($"$SYS.REQ.SERVER.{system.ServerInfo!.Id}.RELOAD", "", cancellationToken: Ct);
        }

        await StartMasterAsync();
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);

        await LetInAsync("w1");
        await using var worker = Worker("w1");
        Assert.True((await RegisterAsync(worker, "w1")).Accepted);
    }

    [Fact]
    public async Task What_git_is_to_sign_in_with_is_told_to_the_worker_that_asks_only()
    {
        await LetInAsync("w1");
        await LetInAsync("w2");
        await using var worker = Worker("w1");
        await using var other = Worker("w2");
        Assert.True((await RegisterAsync(worker, "w1")).Accepted);
        await using var others = await other.SubscribeCoreAsync<byte[]>($"{Subjects.WorkerInbox("w2")}.>", cancellationToken: Ct);
        await other.PingAsync(Ct);

        // An answer sent astray would come before that to the request after it.
        await worker.PublishAsync(
            Subjects.GitSignIn("w1"), ProtocolJson.Serialize(new GitSignInRequest("t1", "app")), replyTo: $"{Subjects.WorkerInbox("w2")}.x", serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
        var signIns = new MasterGitSignIns(worker, Options.Create(new WorkerOptions { Id = "w1" }));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => signIns.FindAsync("t1", "app", "https://forge.example/app.git", Ct));

        Assert.Contains("not at work on a task t1", refused.Message, StringComparison.Ordinal);
        await other.PingAsync(Ct);
        Assert.False(others.Msgs.TryRead(out _));
    }

    [Fact]
    public async Task Worker_reaches_only_what_is_its_own()
    {
        await LetInAsync("w1");
        await LetInAsync("w2");
        await using var master = Master();
        await using var worker = Worker("w1");
        await using var other = Worker("w2");
        Assert.True((await RegisterAsync(worker, "w1")).Accepted);
        Assert.True((await RegisterAsync(other, "w2")).Accepted);

        var seen = new ConcurrentQueue<string>();
        await using var all = await master.SubscribeCoreAsync<string>(">", cancellationToken: Ct);
        await master.PingAsync(Ct);
        // The event comes last: the master takes it from its stream at once, which shows here as the same subject again.
        string[] allowed =
        [
            Subjects.WorkerHeartbeat("w1"), Subjects.WorkerDraft("w1"), Subjects.Registration("w1"), Subjects.Check("w1"), Subjects.GitSignIn("w1"), Subjects.TaskEvents("w1", "t1"),
        ];
        string[] refused =
        [
            Subjects.WorkerCommands("w1"), Subjects.WorkerCommands("w2"), Subjects.TaskEvents("w2", "t1"), Subjects.WorkerHeartbeat("w2"), Subjects.WorkerDraft("w2"),
            Subjects.Registration("w2"), Subjects.Check("w2"), Subjects.GitSignIn("w2"), "_INBOX.x", $"{Subjects.WorkerInbox("w2")}.x",
            $"$JS.API.STREAM.DELETE.{Subjects.CommandsStream}", $"$JS.API.STREAM.INFO.{Subjects.CommandsStream}", $"$JS.API.STREAM.MSG.GET.{Subjects.EventsStream}",
            $"$JS.API.CONSUMER.CREATE.{Subjects.CommandsStream}.mine", $"$JS.API.CONSUMER.MSG.NEXT.{Subjects.CommandsStream}.worker-w2",
            $"$JS.API.CONSUMER.DELETE.{Subjects.CommandsStream}.worker-w1", $"$JS.API.STREAM.INFO.OBJ_skipestro-components",
            $"$JS.API.STREAM.DELETE.OBJ_{ReleaseStore.Bucket}", $"$O.{ReleaseStore.Bucket}.C.x", "$SYS.REQ.SERVER.PING", "anything",
        ];
        foreach (var subject in refused.Concat(allowed))
        {
            await worker.PublishAsync(subject, "mark", cancellationToken: Ct);
        }

        while (!seen.Contains(allowed[^1]))
        {
            var message = await all.Msgs.ReadAsync(Ct);
            if (message.Data == "mark")
            {
                seen.Enqueue(message.Subject);
            }
        }

        Assert.Equal(allowed, seen);

        // Nor does it hear of the others.
        await using var spying = await worker.SubscribeCoreAsync<string>(">", cancellationToken: Ct);
        await using var inbox = await worker.SubscribeCoreAsync<string>("_INBOX.>", cancellationToken: Ct);
        await worker.PingAsync(Ct);
        await master.PublishAsync("_INBOX.secret", "mark", cancellationToken: Ct);
        await master.PublishAsync(Subjects.WorkerCommands("w2"), "mark", cancellationToken: Ct);
        await master.PingAsync(Ct);
        await worker.PingAsync(Ct);
        Assert.False(spying.Msgs.TryRead(out _));
        Assert.False(inbox.Msgs.TryRead(out _));
    }

    [Fact]
    public async Task Worker_takes_its_commands_and_the_releases()
    {
        await LetInAsync("w1");
        await using var master = Master();
        await using var worker = Worker("w1");
        Assert.True((await RegisterAsync(worker, "w1")).Accepted);

        var command = Guid.NewGuid();
        await new NatsPublisher(NatsServer.JetStream(master)).PublishAsync(Subjects.WorkerCommands("w1"), command, new byte[] { 7 }, Ct);
        var jetStream = NatsServer.JetStream(worker);
        var consumer = await StreamTopology.GetWorkerConsumerAsync(jetStream, "w1", NullLogger.Instance, Ct);
        var message = await consumer.NextAsync(NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
        Assert.Equal([7], message!.Data!);
        await message.AckAsync(new AckOpts { DoubleAck = true }, Ct);

        var content = LargeObject();
        await File.WriteAllBytesAsync(Path.Combine(_folder, "worker.zip"), content, Ct);
        await new ReleaseStore(NatsServer.JetStream(master)).PublishAsync("1.0.0", _folder, ["worker.zip"], Ct);
        var fetched = Path.Combine(_folder, "fetched.zip");
        await new ReleaseStore(jetStream).DownloadAsync("1.0.0", "worker.zip", fetched, Ct).WaitAsync(FetchTimeout, Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(fetched, Ct));
    }

    [Fact]
    public async Task Skipestro_command_keeps_components_there_and_nothing_else()
    {
        var content = LargeObject();
        await using (var store = new NatsComponentStore(new Uri(_nats.Url), ComponentsKey))
        {
            Assert.Null(await store.ReadAsync("index", Ct));
            await store.WriteAsync("index", content, Ct);
            await store.WriteAsync("index", content, Ct);
            await store.WriteAsync("old", content, Ct);
            await store.DeleteAsync("old", Ct);
            Assert.Equal(content, await store.ReadAsync("index", Ct).WaitAsync(FetchTimeout, Ct));
            Assert.Equal(["index"], await store.ListAsync(Ct));
        }

        await using var keyless = new NatsComponentStore(new Uri(_nats.Url), Path.Combine(_folder, "none"));
        await Assert.ThrowsAsync<CliException>(() => keyless.ReadAsync("index", Ct));

        await using var same = new NatsConnection(NatsKey.Load(ComponentsKey).SignIn(new NatsOpts { Url = _nats.Url }));
        await using var master = Master();
        await using var all = await master.SubscribeCoreAsync<string>("swarm.>", cancellationToken: Ct);
        await master.PingAsync(Ct);
        await same.PublishAsync(Subjects.WorkerCommands("w1"), "mark", cancellationToken: Ct);
        await same.PingAsync(Ct);
        await master.PingAsync(Ct);
        Assert.False(all.Msgs.TryRead(out _));
    }

    /// <summary>So large that the server waits, in the midst of sending it, for word that the client keeps up.</summary>
    private static byte[] LargeObject()
    {
        var content = new byte[16_000_000];
        Random.Shared.NextBytes(content);
        return content;
    }

    [Fact]
    public async Task Key_that_is_none_or_another_workers_is_refused()
    {
        await LetInAsync("w1");
        await AddTunnelAsync("w2");

        async Task<HttpStatusCode> SetAsync(string name, string key)
        {
            using var response = await _http.PutAsJsonAsync($"/tunnels/{name}/nats-key", new NatsKeyRequest(key), Ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Conflict, await SetAsync("w2", Key("w1").PublicKey));
        Assert.Equal(HttpStatusCode.BadRequest, await SetAsync("w2", "U } ] }"));
        Assert.Equal(HttpStatusCode.BadRequest, await SetAsync("w2", Key("w2").Seed));
        Assert.Equal(HttpStatusCode.NotFound, await SetAsync("w3", Key("w3").PublicKey));

        // The master's own, which would keep NATS from starting if it were in the file twice.
        Assert.Equal(HttpStatusCode.NoContent, await SetAsync("w2", _access.Master!.PublicKey));
        await _master.StopAsync(Ct);
        _access.Write([new NatsWorker("w2", _access.Master!.PublicKey)]);
        Assert.Equal(2, (await ReadAccessAsync()).Split(_access.Master!.PublicKey).Length);
    }

    /// <summary>The file, which the master may be replacing at the moment.</summary>
    private async Task<string> ReadAccessAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var file = new FileStream(AccessFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                return await reader.ReadToEndAsync(Ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                await Task.Delay(50, Ct);
            }
        }
    }

    private NatsKey Key(string id) => NatsKey.Load(Path.Combine(_folder, "workers", $"{id}.key"));

    private NatsConnection Worker(string id) =>
        new(Key(id).SignIn(new NatsOpts { Url = _nats.Url, ReconnectWaitMin = TimeSpan.FromMilliseconds(200) }) with { InboxPrefix = Subjects.WorkerInbox(id) });

    private NatsConnection Master() => new(_access.Master!.SignIn(new NatsOpts { Url = _nats.Url }));

    private async Task AddTunnelAsync(string id)
    {
        using var added = await _http.PutAsJsonAsync($"/tunnels/{id}", new TunnelRequest("agent@localhost", ["ssh-ed25519 AAAA"]), Ct);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
    }

    private async Task LetInAsync(string id)
    {
        await AddTunnelAsync(id);
        using var set = await _http.PutAsJsonAsync($"/tunnels/{id}/nats-key", new NatsKeyRequest(Key(id).PublicKey), Ct);
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);
        await WaitForAsync(async () => (await ReadAccessAsync()).Contains(Key(id).PublicKey, StringComparison.Ordinal));
        await ReloadAsync();
        await WaitForAsync(async () =>
        {
            await using var probe = Worker(id);
            return await Record.ExceptionAsync(async () => await probe.ConnectAsync()) is null;
        });
    }

    /// <summary>The server is in a container, which the file has to be brought into before the master has it read again.</summary>
    private async Task ReloadAsync()
    {
        await _nats.SetAccessAsync(await ReadAccessAsync(), Ct);
        _master.Services.GetRequiredService<NatsAccessService>().Change();
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "It did not come about in 30 s.");
            await Task.Delay(100, Ct);
        }
    }

    private static async Task<RegisterReply> RegisterAsync(NatsConnection worker, string id)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var reply = await worker.RequestAsync(
                    Subjects.Registration(id),
                    ProtocolJson.Serialize(new RegisterRequest(id, Protocol.Version, [], [])),
                    requestSerializer: NatsRawSerializer<byte[]>.Default,
                    replySerializer: NatsRawSerializer<byte[]>.Default,
                    cancellationToken: Ct);
                return ProtocolJson.Deserialize<RegisterReply>(reply.Data ?? []);
            }
            catch (NatsException) when (attempt < 50)
            {
                await Task.Delay(200, Ct);
            }
        }
    }
}
