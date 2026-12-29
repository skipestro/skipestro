using Dapper;
using NATS.Client.Core;
using Skipestro.Contracts;
using Skipestro.Messaging;
using Skipestro.Messaging.Releases;
using Skipestro.Messaging.Sqlite;
using Skipestro.Messaging.Tests;
using Skipestro.Tests.Shared;
using Skipestro.Worker.Updates;

namespace Skipestro.Worker.Tests;

/// <summary>Prepares releases, the real worker among them, which then tries itself with the fake herdr-core.</summary>
[Trait("Needs", "Docker")]
public sealed class PreparationTests : IAsyncLifetime
{
    private const string NoWorkerExe = "A release holds the worker for Windows only.";

    private readonly NatsServer _nats = new();
    private readonly string _root = Directory.CreateTempSubdirectory("skipestro prepare ").FullName;
    private NatsConnection _connection = null!;
    private SqliteDatabase _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string New => Path.Combine(_root, "versions", "2.0.0");

    public async ValueTask InitializeAsync()
    {
        await _nats.InitializeAsync();
        _connection = new NatsConnection(new NatsOpts { Url = _nats.Url });
        Directory.CreateDirectory(Path.Combine(_root, "versions", "1.0.0"));
        Directory.CreateDirectory(Path.Combine(_root, "versions", "0.9.0"));
        _database = new SqliteDatabase(Path.Combine(_root, "worker.db"));
        await using var connection = await _database.OpenAsync(Ct);
        await connection.ExecuteAsync("CREATE TABLE before_it (id INTEGER)");
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
        await _nats.DisposeAsync();
    }

    [Fact]
    public async Task Version_that_passes_its_check_is_ready_and_the_database_untouched()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NoWorkerExe);
        using var release = new TestRelease("2.0.0", AppContext.BaseDirectory);
        await using var asked = await AnswerAsync(new RegisterReply(true));

        await PrepareAsync(release, release.Trust);

        // Again, as after the master lost the connection.
        await PrepareAsync(release, release.Trust);

        Assert.True(File.Exists(Path.Combine(New, "Skipestro.Worker.exe")));
        Assert.Equal(["1.0.0", "2.0.0"], Directory.GetDirectories(Path.Combine(_root, "versions")).Select(Path.GetFileName).Order());
        Assert.Equal(["nats.key", "nats.key.pub", "worker.db"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Where(n => n is not ("versions" or "hc.log") && !n!.StartsWith("worker.db-", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal(2, asked.Requests.Count);
        Assert.All(asked.Requests, r => Assert.Equal(("w1", Protocol.Version), (r.WorkerId, r.ProtocolVersion)));
        await using var connection = await _database.OpenAsync(Ct);
        Assert.Equal(["before_it"], await connection.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'table'"));
    }

    [Fact]
    public async Task Version_the_master_would_refuse_is_not_kept()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), NoWorkerExe);
        using var release = new TestRelease("2.0.0", AppContext.BaseDirectory);
        await using var asked = await AnswerAsync(new RegisterReply(false, "Too new."));

        var error = await Assert.ThrowsAsync<ReleaseException>(() => PrepareAsync(release, release.Trust));

        Assert.Contains("Too new.", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(New));
    }

    [Fact]
    public async Task Version_that_cannot_be_started_is_not_kept()
    {
        using var release = new TestRelease("2.0.0");

        var error = await Assert.ThrowsAsync<ReleaseException>(() => PrepareAsync(release, release.Trust));

        Assert.Contains("could not be started", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(New));
    }

    [Fact]
    public async Task Release_that_is_older_changed_or_signed_by_another_key_is_not_taken()
    {
        using var release = new TestRelease("2.0.0");
        using var other = new TestRelease("2.0.0");
        await Assert.ThrowsAsync<ReleaseException>(() => PrepareAsync(release, other.Trust));
        await Assert.ThrowsAsync<ReleaseException>(() => PrepareAsync(release, release.Trust, "0.9.0"));

        // An older one under the name of a newer.
        await Assert.ThrowsAsync<ReleaseException>(() => PrepareAsync(release, release.Trust, "3.0.0"));
        release.Tamper();
        await Assert.ThrowsAsync<ReleaseException>(() => PrepareAsync(release, release.Trust));

        Assert.DoesNotContain(Directory.GetDirectories(Path.Combine(_root, "versions")).Select(Path.GetFileName), n => n is "2.0.0" or "3.0.0" or "2.0.0.partial");
    }

    [Fact]
    public async Task Store_keeps_only_the_release_published_last()
    {
        using var older = new TestRelease("2.0.0");
        using var newer = new TestRelease("2.1.0");
        var store = new ReleaseStore(NatsServer.JetStream(_connection));
        await store.PublishAsync("2.0.0", older.Folder, TestRelease.Files, Ct);
        await store.PublishAsync("2.1.0", newer.Folder, TestRelease.Files, Ct);

        // Again, as after a restart of the master.
        await store.PublishAsync("2.1.0", newer.Folder, TestRelease.Files, Ct);

        var file = Path.Combine(_root, "got");
        await store.DownloadAsync("2.1.0", ReleaseManifest.FileName, file, Ct);
        Assert.Equal(newer.Manifest, await File.ReadAllBytesAsync(file, Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => store.DownloadAsync("2.0.0", ReleaseManifest.FileName, file, Ct));
    }

    private async Task PrepareAsync(TestRelease release, ReleaseTrust trust, string version = "2.0.0")
    {
        var store = new ReleaseStore(NatsServer.JetStream(_connection));
        await store.PublishAsync(version, release.Folder, TestRelease.Files, Ct);
        await new Preparation(_connection, store, trust, _database, _root, Path.Combine(_root, "nats.key"))
        {
            Own = Path.Combine(_root, "versions", "1.0.0"),
            Environment = new Dictionary<string, string>
            {
                ["Worker__Id"] = "w1",
                ["Worker__NatsUrl"] = _nats.Url,
                ["Hc__Command"] = "dotnet",
                ["Hc__Arguments__0"] = Path.Combine(AppContext.BaseDirectory, "Skipestro.FakeHc.dll"),
                ["Hc__Arguments__1"] = Path.Combine(_root, "hc.log"),
            },
        }.RunAsync(version, Ct);
    }

    private async Task<Master> AnswerAsync(RegisterReply reply)
    {
        var subscription = await _connection.SubscribeCoreAsync(Subjects.AllChecks, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
        await _connection.PingAsync(Ct);
        return new Master(subscription, reply);
    }

    /// <summary>Answers the checks as the master does.</summary>
    private sealed class Master : IAsyncDisposable
    {
        private readonly INatsSub<byte[]> _subscription;
        private readonly Task _answering;

        public Master(INatsSub<byte[]> subscription, RegisterReply reply)
        {
            _subscription = subscription;
            _answering = AnswerAsync(reply);
        }

        public List<CheckRequest> Requests { get; } = [];

        public async ValueTask DisposeAsync()
        {
            await _subscription.DisposeAsync();
            await _answering;
        }

        private async Task AnswerAsync(RegisterReply reply)
        {
            await foreach (var message in _subscription.Msgs.ReadAllAsync(Ct))
            {
                Requests.Add(ProtocolJson.Deserialize<CheckRequest>(message.Data!));
                await message.ReplyAsync(ProtocolJson.Serialize(reply), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
            }
        }
    }
}
