using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Tests.Shared;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentSwarm.Updater.Tests;

/// <summary>Updates a master made of text files, whose service and answers are made up.</summary>
public sealed class MasterUpdaterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm updater ").FullName;
    private readonly FakeMaster _master;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Database => At("data/Master/data/master.db");

    public MasterUpdaterTests()
    {
        Write("programs/Master/AgentSwarm.Master.exe", "1.0.0+abc");
        Write("programs/Master/gone.txt", "only in the old one");
        Write("programs/Cli/agentswarm.exe", "1.0.0");
        Write("programs/Updater/AgentSwarm.Updater.exe", "1.0.0");
        Directory.CreateDirectory(At("data/Master/data"));
        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Execute("CREATE TABLE of_1 (id INTEGER)");
        }

        _master = new FakeMaster(At("programs/Master/AgentSwarm.Master.exe"), Database);
    }

    public void Dispose()
    {
        _master.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Newer_release_takes_the_place_of_the_master_the_command_and_the_updater()
    {
        using var release = Release("2.0.0");

        await UpdateAsync(release);

        Assert.Equal(["stop", "start"], _master.Calls);
        Assert.Equal("2.0.0", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.False(File.Exists(At("programs/Master/gone.txt")));
        Assert.Equal("2.0.0", Read("programs/Cli/agentswarm.exe"));
        Assert.Equal("2.0.0", Read("programs/Updater/AgentSwarm.Updater.exe"));
        Assert.Equal(["of_1"], await TablesAsync(At("data/Master/backup/2.0.0/master.db")));
        Assert.Equal(("2.0.0", "Done", null), Status());
        Assert.False(Directory.Exists(At("programs/Updater/staging")));

        // The same again is no update.
        await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release));
        Assert.Equal(2, _master.Calls.Count);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("0.9.0")]
    public async Task Release_that_is_no_newer_changes_nothing(string version)
    {
        using var release = Release(version);

        await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release));

        AssertUntouched();
    }

    [Fact]
    public async Task Release_signed_by_another_key_or_changed_since_changes_nothing()
    {
        using var release = Release("2.0.0");
        using var other = Release("2.0.0");
        await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release, other.Trust));
        AssertUntouched();

        await File.AppendAllTextAsync(Path.Combine(release.Folder, ReleaseManifest.Cli), "x", Ct);
        await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release));
        AssertUntouched();
        Assert.Contains("cli.zip", Status().Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Version_that_fails_before_it_began_its_work_is_taken_back_with_the_database()
    {
        using var release = Release("2.0.0");
        _master.OnStart = version => version == "2.0.0" ? Migrated(begun: false) : true;

        await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release));

        Assert.Equal(["stop", "start", "stop for good", "start"], _master.Calls);
        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.Equal("only in the old one", Read("programs/Master/gone.txt"));
        Assert.Equal("1.0.0", Read("programs/Cli/agentswarm.exe"));
        Assert.Equal(["of_1"], await TablesAsync(Database));
        Assert.StartsWith("The last version is back", Status().Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(At("programs/Master.failed")));
    }

    [Fact]
    public async Task Version_that_began_its_work_stays_even_if_it_does_not_answer()
    {
        using var release = Release("2.0.0");
        _master.OnStart = _ => Migrated(begun: true);

        await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release));

        Assert.Equal(["stop", "start", "stop for good", "start"], _master.Calls);
        Assert.Equal("2.0.0", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.Contains("of_2", await TablesAsync(Database));
        Assert.Contains("not taken back", Status().Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Master_whose_folder_is_held_open_goes_on_as_it_was()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only on Windows does an open file keep its folder from being removed or renamed.");
        using var release = Release("2.0.0");
        await using (File.Open(At("programs/Master/gone.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<ReleaseException>(() => UpdateAsync(release));
        }

        Assert.Equal(["stop", "start"], _master.Calls);
        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
    }

    private bool Migrated(bool begun)
    {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Execute("CREATE TABLE IF NOT EXISTS of_2 (id INTEGER); CREATE TABLE IF NOT EXISTS node_starts (version TEXT)");
        if (begun)
        {
            connection.Execute("INSERT INTO node_starts VALUES ('2.0.0')");
        }

        return false;
    }

    private async Task UpdateAsync(TestRelease release, ReleaseTrust? trust = null)
    {
        Write("data/Master/appsettings.json", JsonSerializer.Serialize(new { Master = new { DatabasePath = Database, Releases = new { Source = release.Folder } } }));
        using var http = new HttpClient(_master, disposeHandler: false);
        await new MasterUpdater(
            new UpdaterOptions { InstallRoot = At("programs"), DataRoot = At("data"), Url = "http://localhost:1" },
            trust ?? release.Trust, _master, http, TimeProvider.System, NullLogger<MasterUpdater>.Instance)
        {
            StartTimeout = TimeSpan.FromSeconds(1),
            MoveTimeout = TimeSpan.FromSeconds(1),
            VersionOf = File.ReadAllText,
            Own = At("programs/Updater/AgentSwarm.Updater.exe"),
        }.RunAsync(Ct);
    }

    private static TestRelease Release(string version) => new(version, new Dictionary<string, byte[]>
    {
        [ReleaseManifest.Master] = Zip("AgentSwarm.Master.exe", version),
        [ReleaseManifest.Cli] = Zip("agentswarm.exe", version),
        [ReleaseManifest.Updater] = Encoding.UTF8.GetBytes(version),
    });

    private static byte[] Zip(string name, string content)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry(name).Open()))
        {
            writer.Write(content);
        }

        return stream.ToArray();
    }

    private void AssertUntouched()
    {
        Assert.Empty(_master.Calls);
        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.Equal("Failed", Status().Step);
    }

    private (string Version, string Step, string? Error) Status()
    {
        var status = UpdaterStatus.Read(At("data/Updater/status.json"))!;
        return (status.Version, status.Step, status.Error);
    }

    private static async Task<IEnumerable<string>> TablesAsync(string database)
    {
        await using var connection = await new SqliteDatabase(database).OpenAsync(Ct);
        return await connection.QueryAsync<string>("SELECT name FROM sqlite_master ORDER BY name");
    }

    private string At(string path) => Path.GetFullPath(Path.Combine(_root, path));

    private string Read(string path) => File.ReadAllText(At(path));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
    }

    /// <summary>The master's service and its HTTP answers: the version in the program file while it is up.</summary>
    private sealed class FakeMaster(string program, string database) : HttpMessageHandler, IMasterService
    {
        private string? _running;

        public List<string> Calls { get; } = [];

        /// <summary>Whether the version comes up.</summary>
        public Func<string, bool> OnStart { get; set; } = _ => true;

        public void Stop(bool keepDown = false)
        {
            Calls.Add(keepDown ? "stop for good" : "stop");
            _running = null;
        }

        public void Start()
        {
            Assert.True(File.Exists(database));
            Calls.Add("start");
            var version = File.ReadAllText(program);
            _running = OnStart(version) ? version : null;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _running is null
                ? throw new HttpRequestException("Connection refused")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"version":"{{_running}}"}""") });
    }
}
