using System.IO.Compression;
using System.Text.Json;
using AgentSwarm.Cli.Masters;
using AgentSwarm.Cli.Upgrades;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Tests.Shared;
using Dapper;
using Microsoft.Data.Sqlite;

namespace AgentSwarm.Cli.Tests;

/// <summary>Installs a master made of text files, whose service and script are made up.</summary>
public sealed class MasterInstallationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agentswarm master ").FullName;
    private readonly List<string> _calls = [];
    private readonly HttpClient _http = new();
    private readonly FakeSetup _setup;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Database => At("data/Master/data/master.db");

    public MasterInstallationTests()
    {
        _setup = new FakeSetup(At("programs/Master"), _calls);
        Write("programs/Master/AgentSwarm.Master.exe", "1.0.0+abc");
        Write("programs/Master/gone.txt", "only in the old one");
        Write("data/Master/appsettings.json", JsonSerializer.Serialize(new { Master = new { DatabasePath = Database } }));
        Directory.CreateDirectory(At("data/Master/data"));
        Execute("CREATE TABLE of_1 (id INTEGER)");
    }

    public void Dispose()
    {
        _http.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Newer_version_takes_the_place_of_the_master_and_a_copy_of_the_database_is_kept()
    {
        using var release = Release("2.0.0");

        await InstallAsync(release, "2.0.0");

        Assert.Equal(["stop", $"script -Source {At("programs/Setup/master")} -User PC\\me"], _calls);
        Assert.Equal("2.0.0", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.False(File.Exists(At("programs/Master/gone.txt")));
        Assert.Equal(["of_1"], await TablesAsync(At("data/Master/backup/2.0.0/master.db")));
        Assert.Equal(["Master"], Directory.GetFileSystemEntries(At("programs")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task First_installation_has_nothing_to_go_back_to()
    {
        Directory.Delete(At("programs"), recursive: true);
        Directory.Delete(At("data"), recursive: true);
        using var release = Release("2.0.0");
        (_setup.Copies, _setup.OnRun) = (false, () => throw new CliException("No winget."));

        Assert.Equal("No winget.", (await RefusedAsync(release, "2.0.0")).Message);
        (_setup.Copies, _setup.OnRun) = (true, () => { });
        await InstallAsync(release, "2.0.0");

        Assert.DoesNotContain("stop", _calls);
        Assert.Equal("2.0.0", Read("programs/Master/AgentSwarm.Master.exe"));
    }

    [Fact]
    public async Task Release_that_is_older_changed_or_signed_by_another_key_changes_nothing()
    {
        using var older = Release("0.9.0");
        Assert.Contains("newer", (await RefusedAsync(older, "0.9.0")).Message, StringComparison.Ordinal);

        using var release = Release("2.0.0");
        Assert.Contains("not signed", (await RefusedAsync(release, "2.0.0", older.Trust)).Message, StringComparison.Ordinal);
        Assert.Contains("not 2.1.0", (await RefusedAsync(release, "2.1.0")).Message, StringComparison.Ordinal);
        await File.AppendAllTextAsync(Path.Combine(release.Folder, ReleaseManifest.Master), "x", Ct);
        Assert.Contains("master.zip", (await RefusedAsync(release, "2.0.0")).Message, StringComparison.Ordinal);

        Assert.Empty(_calls);
        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
    }

    [Fact]
    public async Task Database_a_newer_version_worked_with_is_refused_even_if_no_master_is_installed()
    {
        Directory.Delete(At("programs/Master"), recursive: true);
        Begin("3.0.0");
        using var release = Release("2.0.0");

        Assert.Contains("Version 3.0.0", (await RefusedAsync(release, "2.0.0")).Message, StringComparison.Ordinal);

        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Version_that_fails_before_it_began_its_work_is_taken_back_with_the_database()
    {
        using var release = Release("2.0.0");
        _setup.OnRun = () =>
        {
            Execute("CREATE TABLE of_2 (id INTEGER)");
            throw new CliException("No answer.");
        };

        var refused = await RefusedAsync(release, "2.0.0");

        Assert.StartsWith("The last version, 1.0.0, is back: No answer.", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["stop", "stop for good", "start"], _calls.Where(c => !c.StartsWith("script", StringComparison.Ordinal)));
        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.Equal("only in the old one", Read("programs/Master/gone.txt"));
        Assert.Equal(["of_1"], await TablesAsync(Database));
        Assert.Equal(["Master"], Directory.GetFileSystemEntries(At("programs")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Version_that_began_its_work_stays_even_if_it_does_not_answer()
    {
        using var release = Release("2.0.0");
        _setup.OnRun = () =>
        {
            Begin("2.0.0");
            throw new CliException("No answer.");
        };

        Assert.Contains("not taken back", (await RefusedAsync(release, "2.0.0")).Message, StringComparison.Ordinal);

        Assert.Equal("start", _calls[^1]);
        Assert.Equal("2.0.0", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.Contains("node_starts", await TablesAsync(Database));
    }

    [Fact]
    public async Task Repair_that_fails_before_the_program_is_there_puts_it_back_and_keeps_the_database()
    {
        Begin("1.0.0");
        using var release = Release("1.0.0");
        _setup.Copies = false;
        _setup.OnRun = () =>
        {
            Execute("CREATE TABLE of_now (id INTEGER)");
            throw new CliException("No winget.");
        };

        Assert.Contains("is back: No winget.", (await RefusedAsync(release, "1.0.0")).Message, StringComparison.Ordinal);

        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
        Assert.Contains("of_now", await TablesAsync(Database));
    }

    [Fact]
    public async Task Master_whose_folder_is_held_open_goes_on_as_it_was()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only on Windows does an open file keep its folder from being removed or renamed.");
        using var release = Release("2.0.0");
        await using (File.Open(At("programs/Master/gone.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Contains("goes on as it was", (await RefusedAsync(release, "2.0.0")).Message, StringComparison.Ordinal);
        }

        Assert.Equal(["stop", "start"], _calls);
        Assert.Equal("1.0.0+abc", Read("programs/Master/AgentSwarm.Master.exe"));
    }

    [Fact]
    public async Task What_is_done_as_an_administrator_is_told_through_the_pipe()
    {
        var name = $"agentswarm-test-{Guid.NewGuid():n}";
        await using var pipe = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.In);
        var told = new List<string>();
        var answer = Elevation.AnswerAsync(name, report =>
        {
            report("Остановка\nof two lines");
            throw new CliException("No winget.");
        });
        await pipe.WaitForConnectionAsync(Ct);

        var failed = await Assert.ThrowsAsync<CliException>(() => Elevation.ReadAsync(pipe, told.Add, Ct));

        Assert.Equal("No winget.", failed.Message);
        Assert.Equal(["Остановка\nof two lines"], told);
        Assert.Equal(1, await answer);
        await Assert.ThrowsAsync<CliException>(() => Elevation.ReadAsync(Stream.Null, told.Add, Ct));
    }

    [Fact]
    public async Task Script_comes_with_the_command_and_its_failure_is_told()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The script is for Windows.");
        var folder = At("it's staged");
        Directory.CreateDirectory(folder);

        // Refused before anything is changed, whoever runs the tests: for want of rights or else of a build.
        var failed = await Assert.ThrowsAsync<CliException>(
            () => new InstallScript(new SystemPrograms()).RunAsync(folder, ["-Source", Path.Combine(folder, "nothing")], _ => { }));

        Assert.Contains(Environment.IsPrivilegedProcess ? "No master build in" : "Administrator", failed.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(folder, "NodeSetup.ps1")));
    }

    private async Task<CliException> RefusedAsync(TestRelease release, string version, ReleaseTrust? trust = null) =>
        await Assert.ThrowsAsync<CliException>(() => InstallAsync(release, version, trust));

    private Task InstallAsync(TestRelease release, string version, ReleaseTrust? trust = null) =>
        new MasterInstallation(
            new MasterPlace(At("programs"), At("data")) { VersionOf = File.ReadAllText }, trust ?? release.Trust, _setup, _setup, _ => { })
        {
            MoveTimeout = TimeSpan.FromSeconds(1),
        }.InstallAsync(version, new ReleaseSource(release.Folder, _http), "PC\\me");

    private static TestRelease Release(string version)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("AgentSwarm.Master.exe").Open()))
        {
            writer.Write(version);
        }

        return new TestRelease(version, new Dictionary<string, byte[]> { [ReleaseManifest.Master] = stream.ToArray() });
    }

    private void Begin(string version) =>
        Execute($"CREATE TABLE node_starts (version TEXT); INSERT INTO node_starts VALUES ('{version}')");

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Execute(sql);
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

    /// <summary>The service, and a script that copies the build and then does what a test has it do.</summary>
    private sealed class FakeSetup(string program, List<string> calls) : IMasterService, IInstallScript
    {
        public bool Copies { get; set; } = true;

        public Action OnRun { get; set; } = () => { };

        public void Stop(bool keepDown = false) => calls.Add(keepDown ? "stop for good" : "stop");

        public void Start() => calls.Add("start");

        public Task RunAsync(string folder, IReadOnlyList<string> arguments, Action<string> report)
        {
            calls.Add($"script {string.Join(' ', arguments)}");
            if (Copies)
            {
                Directory.CreateDirectory(program);
                File.Copy(Path.Combine(arguments[1], "AgentSwarm.Master.exe"), Path.Combine(program, "AgentSwarm.Master.exe"), overwrite: true);
            }

            OnRun();
            return Task.CompletedTask;
        }
    }
}
