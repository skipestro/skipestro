using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker.Updates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace AgentSwarm.Worker.Tests;

public sealed class UpdateServiceTests : IAsyncLifetime
{
    private readonly NatsServer _nats = new();
    private readonly TestRelease _release = new("2.0.0");
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm-worker-").FullName;
    private readonly Lifetime _lifetime = new();
    private volatile UpdateReply _reply = new(null);
    private volatile UpdateRequest? _asked;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Next => Path.Combine(_root, "next");

    private string Installed => Path.Combine(_root, "versions", "2.0.0", "program.txt");

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        _release.Dispose();
        Directory.Delete(_root, recursive: true);
        await _nats.DisposeAsync();
    }

    [Fact]
    public async Task Worker_fetches_the_version_finishes_its_task_and_ends_for_the_start_script()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_root, "failed.json"), """{"version":"1.5.0","at":"2026-01-02T03:04:05.0000000+00:00","error":"Broken."}""", Ct);
        var gate = new WorkerGate(new Launcher(_root));
        _reply = new UpdateReply("2.0.0");
        await RunAsync(gate, _release.Trust, async () =>
        {
            await WaitAsync(() => !gate.TakesTasks);
            Assert.Equal("2.0.0", await File.ReadAllTextAsync(Installed, Ct));
            Assert.False(_lifetime.Stopped);

            gate.Report(running: true);
            await Task.Delay(300, Ct);
            Assert.False(File.Exists(Next));

            gate.Report(running: false);
            await WaitAsync(() => _lifetime.Stopped);
        });

        Assert.Equal("2.0.0", await File.ReadAllTextAsync(Next, Ct));
        Assert.Equal(Launcher.UpdateExitCode, gate.ExitCode);
        Assert.Equal(("1.5.0", "Broken."), (_asked!.FailedVersion, _asked.Error));
        Assert.Equal(["2.0.0"], Directory.GetDirectories(Path.Combine(_root, "versions")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Worker_told_to_change_now_does_not_wait_for_its_task()
    {
        var gate = new WorkerGate(new Launcher(_root));
        _reply = new UpdateReply("2.0.0");
        await RunAsync(gate, _release.Trust, async () =>
        {
            await WaitAsync(() => !gate.TakesTasks);
            gate.Report(running: true);
            _reply = new UpdateReply("2.0.0", Now: true);
            await WaitAsync(() => _lifetime.Stopped);
        });

        Assert.True(File.Exists(Next));
    }

    [Fact]
    public async Task Worker_goes_on_as_it_is_with_a_release_signed_by_another_key()
    {
        using var other = new TestRelease("2.0.0");
        var gate = new WorkerGate(new Launcher(_root));
        _reply = new UpdateReply("2.0.0");
        await RunAsync(gate, other.Trust, async () =>
        {
            await WaitAsync(() => _asked is not null);
            await Task.Delay(1000, Ct);
        });

        Assert.True(gate.TakesTasks);
        Assert.False(File.Exists(Installed));
        Assert.False(File.Exists(Next));
    }

    [Fact]
    public async Task Worker_does_not_go_back_to_an_older_version()
    {
        var gate = new WorkerGate(new Launcher(_root));
        _reply = new UpdateReply("0.9.0");
        await RunAsync(gate, _release.Trust, async () =>
        {
            await WaitAsync(() => _asked is not null);
            await Task.Delay(500, Ct);
        });

        Assert.True(gate.TakesTasks);
        Assert.False(_lifetime.Stopped);
    }

    [Fact]
    public async Task Version_on_trial_takes_no_tasks_before_the_master_has_taken_it_in()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "trial"), "2.0.0", Ct);
        var gate = new WorkerGate(new Launcher(_root));
        var open = gate.WaitUntilOpenAsync(Ct);
        gate.Refuse();
        Assert.False(open.IsCompleted);
        Assert.False(File.Exists(Path.Combine(_root, "accepted")));

        gate.Accept();

        await open;
        Assert.True(gate.TakesTasks);
        Assert.True(File.Exists(Path.Combine(_root, "accepted")));
    }

    [Fact]
    public async Task Store_keeps_only_the_release_published_last()
    {
        using var newer = new TestRelease("2.1.0");
        await using var connection = new NatsConnection(new NatsOpts { Url = _nats.Url });
        var store = new ReleaseStore(NatsServer.JetStream(connection));
        await store.PublishAsync("2.0.0", _release.Folder, TestRelease.Files, Ct);
        await store.PublishAsync("2.1.0", newer.Folder, TestRelease.Files, Ct);

        // Again, as after a restart of the master.
        await store.PublishAsync("2.1.0", newer.Folder, TestRelease.Files, Ct);

        var file = Path.Combine(_root, "got");
        await store.DownloadAsync("2.1.0", ReleaseManifest.FileName, file, Ct);
        Assert.Equal(newer.Manifest, await File.ReadAllBytesAsync(file, Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => store.DownloadAsync("2.0.0", ReleaseManifest.FileName, file, Ct));
    }

    private async Task RunAsync(WorkerGate gate, ReleaseTrust trust, Func<Task> act)
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = _nats.Url });
        var store = new ReleaseStore(NatsServer.JetStream(connection));
        await store.PublishAsync("2.0.0", _release.Folder, TestRelease.Files, Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var subscription = await connection.SubscribeCoreAsync(Subjects.Update, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
        await connection.PingAsync(Ct);
        var answering = Task.Run(
            async () =>
            {
                await foreach (var message in subscription.Msgs.ReadAllAsync(stop.Token))
                {
                    _asked = ProtocolJson.Deserialize<UpdateRequest>(message.Data ?? []);
                    await message.ReplyAsync(ProtocolJson.Serialize(_reply), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: stop.Token);
                }
            },
            Ct);
        using var service = new UpdateService(
            connection,
            store,
            trust,
            gate,
            Options.Create(new WorkerOptions { UpdateInterval = TimeSpan.FromMilliseconds(100) }),
            _lifetime,
            TimeProvider.System,
            NullLogger<UpdateService>.Instance,
            new Launcher(_root));
        await service.StartAsync(Ct);
        try
        {
            await act();
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answering);
        }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "It did not happen in time.");
            await Task.Delay(50, Ct);
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }

        public CancellationToken ApplicationStarted => default;

        public CancellationToken ApplicationStopping => default;

        public CancellationToken ApplicationStopped => default;

        public void StopApplication() => Stopped = true;
    }
}
