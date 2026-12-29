using System.IO.Compression;
using System.Net;
using Skipestro.Cli.Masters;
using Skipestro.Cli.RestorePoints;
using Skipestro.Cli.Upgrades;
using Skipestro.HerdrMods;
using Skipestro.Messaging.Releases;
using Skipestro.Tests.Shared;

namespace Skipestro.Cli.Tests;

/// <summary>Upgrades a command made of text files.</summary>
public sealed class UpgradeCommandsTests : IDisposable
{
    private const string Repository = "https://github.com/acme/skipestro";
    private const string All = $"{Repository}#prereleases";

    private readonly string _root = Directory.CreateTempSubdirectory("skipestro upgrade ").FullName;
    private readonly FakeTerminal _terminal = new();
    private readonly NextCommand _next = new();
    private readonly FakeGitHub _gitHub = new();
    private readonly FakeElevation _elevation = new();
    private readonly List<string?> _told = [];
    private bool _masterAnswers = true;
    private bool _masterRefuses;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => Path.Combine(_root, "Cli");

    private string Home => Path.Combine(_root, "herdr");

    public UpgradeCommandsTests()
    {
        Write("Cli/program.txt", "1.0.0");
        Write("Cli/worker/gone.txt", "only in the old one");
    }

    public void Dispose()
    {
        _gitHub.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Newer_command_takes_the_place_of_this_one_and_does_the_rest()
    {
        using var release = Release("2.0.0");
        _next.ExitCode = 3;

        Assert.Equal(3, await Create(release.Trust).UpgradeAsync(null, release.Folder, ["--app-home", "x"], Ct));

        Assert.Equal("2.0.0", Read("Cli/program.txt"));
        Assert.False(Directory.Exists(Path.Combine(Folder, "worker")));
        Assert.Equal(["Cli"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
        Assert.Equal(["upgrade", "2.0.0", "--source", release.Folder, "--app-home", "x"], Assert.Single(_next.Runs));
    }

    [Fact]
    public async Task Files_that_are_in_use_are_replaced_and_removed_by_a_later_run()
    {
        using var release = Release("2.0.0");
        // As Windows holds the files of a running program: they can be renamed, but neither written nor removed for good.
        await using (File.Open(Path.Combine(Folder, "program.txt"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            await Create(release.Trust).UpgradeAsync(null, release.Folder, [], Ct);
            Assert.Equal("2.0.0", Read("Cli/program.txt"));
        }

        using var newer = Release("3.0.0");
        await Create(newer.Trust, "2.0.0").UpgradeAsync(null, newer.Folder, [], Ct);

        Assert.Equal("3.0.0", Read("Cli/program.txt"));
        Assert.Equal(["Cli"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Command_stays_whole_if_a_file_cannot_be_moved()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only on Windows does an open file keep from being renamed.");
        using var release = Release("2.0.0");
        await using (File.Open(Path.Combine(Folder, "worker", "gone.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var refused = await Assert.ThrowsAsync<CliException>(() => Create(release.Trust).UpgradeAsync(null, release.Folder, [], Ct));
            Assert.Contains("left as it was", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal("1.0.0", Read("Cli/program.txt"));
        Assert.Equal("only in the old one", Read("Cli/worker/gone.txt"));
        Assert.Empty(_next.Runs);
    }

    [Fact]
    public async Task Release_that_is_older_changed_or_signed_by_another_key_changes_nothing()
    {
        using var older = Release("0.9.0");
        Assert.Contains("older", (await RefusedAsync(older, older.Trust)).Message, StringComparison.Ordinal);

        using var release = Release("2.0.0");
        Assert.Contains("not signed", (await RefusedAsync(release, older.Trust)).Message, StringComparison.Ordinal);
        Assert.Contains("not 2.1.0", (await RefusedAsync(release, release.Trust, "2.1.0")).Message, StringComparison.Ordinal);
        Assert.Contains("no version", (await RefusedAsync(release, release.Trust, "../x")).Message, StringComparison.Ordinal);

        await File.AppendAllTextAsync(Path.Combine(release.Folder, ReleaseManifest.Cli), "x", Ct);
        Assert.Contains("cli.zip", (await RefusedAsync(release, release.Trust)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Same_version_goes_on_with_the_dashboard_of_those_who_have_one()
    {
        using var release = Release("1.0.0");
        var commands = Create(release.Trust, "1.0.0+abc");

        Assert.Equal(0, await commands.UpgradeAsync(null, release.Folder, [], Ct));
        Assert.False(Directory.Exists(Path.Combine(Home, "mods")));

        Write("herdr/mods/projects/revision.txt", "old");
        Write("herdr/layouts/projects.json", """{ "view": "workers" }""");
        Assert.Equal(0, await commands.UpgradeAsync("1.0.0", release.Folder, [], Ct));

        Assert.Equal(HerdrMod.Revision, Read("herdr/mods/projects/revision.txt").Trim());
        Assert.Empty(_next.Runs);
    }

    [Fact]
    public async Task Installed_master_is_brought_to_the_version_of_the_command_before_the_dashboard()
    {
        using var release = Release("2.0.0");
        var commands = Create(release.Trust, "2.0.0");
        Write("herdr/mods/projects/revision.txt", "old");
        Write("herdr/layouts/projects.json", """{ "view": "workers" }""");
        Write("programs/Master/Skipestro.Master.exe", "1.0.0+abc");

        _elevation.Failure = "The last version is back.";
        await Assert.ThrowsAsync<CliException>(() => commands.UpgradeAsync(null, release.Folder, [], Ct));
        Assert.Equal("old", Read("herdr/mods/projects/revision.txt"));

        _elevation.Failure = null;
        await commands.UpgradeAsync(null, release.Folder, [], Ct);
        Assert.Equal(HerdrMod.Revision, Read("herdr/mods/projects/revision.txt").Trim());
        Assert.Equal(["master", "elevated-install", "--version-to-install", "2.0.0", "--source", release.Folder, "--user", "me"], _elevation.Runs[^1]);

        // No administrator is asked for where there is nothing to do.
        Write("programs/Master/Skipestro.Master.exe", "2.0.0+def");
        await commands.UpgradeAsync(null, release.Folder, [], Ct);
        Assert.Equal(2, _elevation.Runs.Count);
    }

    [Fact]
    public async Task Master_is_installed_only_at_the_version_of_the_command()
    {
        using var release = Release("2.0.0");
        var other = await Assert.ThrowsAsync<CliException>(() => Create(release.Trust).InstallMasterAsync(release.Folder, null, Ct));
        Assert.Contains("skipestro upgrade", other.Message, StringComparison.Ordinal);

        Write("programs/Master/Skipestro.Master.exe", "3.0.0");
        var older = await Assert.ThrowsAsync<CliException>(() => Create(release.Trust, "2.0.0").InstallMasterAsync(release.Folder, null, Ct));
        Assert.Contains("newer", older.Message, StringComparison.Ordinal);
        Assert.Empty(_elevation.Runs);

        // Over itself, to repair it or to let somebody in.
        Write("programs/Master/Skipestro.Master.exe", "2.0.0");
        await Create(release.Trust, "2.0.0").InstallMasterAsync(release.Folder, "PC\\other", Ct);
        Assert.Equal("PC\\other", Assert.Single(_elevation.Runs)[^1]);
    }

    [Fact]
    public async Task Upgrade_waits_for_a_rollback_and_needs_its_restore_point()
    {
        using var release = Release("2.0.0");
        // There is no master to keep.
        await Assert.ThrowsAsync<CliException>(() => Create(release.Trust).UpgradeAsync(null, release.Folder, [], Ct, restorePoint: true, yes: true));
        Assert.Equal("1.0.0", Read("Cli/program.txt"));

        var point = new RestorePoint("id", DateTimeOffset.UtcNow, "0.9.0", Folder, [], [], "{}");
        Store.Write(point with { Rollback = new Rollback("r", RollbackStep.Begun, new Dictionary<string, string>()) });
        Assert.Contains("skipestro rollback", (await RefusedAsync(release, release.Trust)).Message, StringComparison.Ordinal);

        Store.Write(point);
        await Create(release.Trust).UpgradeAsync(null, release.Folder, [], Ct);
        Assert.Equal("2.0.0", Read("Cli/program.txt"));
    }

    [Fact]
    public async Task Repository_on_GitHub_has_several_versions()
    {
        using var latest = Release("2.0.0");
        _gitHub.Folders["release-2.0.0"] = latest.Folder;
        new CliSettings(_root).SaveSource(All);
        var commands = Create(latest.Trust);

        await commands.ListAsync(null, Ct);
        await commands.UpgradeAsync("2.0.0", null, [], Ct);

        Assert.Equal(["  2.0.0  newer", "  1.10.0  newer", "  1.0.0  installed", "  0.9.0"], _terminal.Lines.Where(l => l.StartsWith("  ", StringComparison.Ordinal)));
        Assert.Contains("master      1.0.0", _terminal.Lines);
        Assert.Contains("dashboard   not installed", _terminal.Lines);
        Assert.Contains("/acme/skipestro/releases/download/release-2.0.0/cli.zip", _gitHub.Asked);
        Assert.Equal(["upgrade", "2.0.0", "--source", All], Assert.Single(_next.Runs));
    }

    [Fact]
    public async Task Pre_releases_on_GitHub_are_taken_if_the_source_was_added_with_them()
    {
        using var release = Release("2.0.0");
        _gitHub.Folders["release-2.0.0"] = release.Folder;
        var sources = Sources(release.Trust);
        await sources.AddAsync("ci", Repository, Ct, preReleases: true);
        await sources.AddAsync("stable", Repository, Ct);
        Assert.StartsWith("There is no release yet", _terminal.Lines[^1], StringComparison.Ordinal);
        await Assert.ThrowsAsync<CliException>(() => sources.AddAsync("folder", release.Folder, Ct, preReleases: true));

        await Create(release.Trust).UpgradeAsync(null, null, [], Ct);

        // The next version is told of the pre-releases too, and through it the master.
        Assert.Equal(["upgrade", "2.0.0", "--source", All], Assert.Single(_next.Runs));
        Assert.Equal(All, new ReleaseSource(All, _gitHub.Http).ForMaster);
        await Create(release.Trust, "2.0.0").UpgradeAsync("2.0.0", "ci", [], Ct);
    }

    [Fact]
    public async Task Source_is_taken_by_its_name()
    {
        using var release = Release("2.0.0");
        var sources = Sources(release.Trust);
        await sources.AddAsync("ci", $"{Repository}/releases", Ct);
        await sources.AddAsync("local", release.Folder, Ct);
        _terminal.Lines.Clear();
        sources.List();
        Assert.Equal([$"* ci  {Repository}", $"  local  {release.Folder}"], _terminal.Lines);

        await Create(release.Trust).UpgradeAsync(null, "Local", [], Ct);
        await sources.UseAsync("local", Ct);
        await Create(release.Trust).UpgradeAsync(null, null, [], Ct);
        Assert.All(_next.Runs, r => Assert.Equal(["upgrade", "2.0.0", "--source", release.Folder], r));
        Assert.Equal(2, _next.Runs.Count);

        var unknown = await Assert.ThrowsAsync<CliException>(() => Create(release.Trust).UpgradeAsync(null, "locla", [], Ct));
        Assert.Contains("only ci, local", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Master_is_told_the_source_in_use_and_of_a_folder_that_there_is_none()
    {
        using var release = Release("1.0.0");
        var sources = Sources(release.Trust);
        await sources.AddAsync("ci", Repository, Ct, preReleases: true);
        await sources.AddAsync("local", release.Folder, Ct);
        await sources.UseAsync("local", Ct);
        await sources.UseAsync("ci", Ct);
        Assert.Equal([All, null, All], _told);

        // A source that is only for this time stays out of it.
        _told.Clear();
        await Create(release.Trust).UpgradeAsync(null, "local", [], Ct);
        Assert.Equal([All], _told);

        await sources.RemoveAsync("local", Ct);
        await sources.RemoveAsync("ci", Ct);
        Assert.Equal([All, null], _told);

        // Without any source the master is left as it is.
        await Create(release.Trust).UpgradeAsync(null, release.Folder, [], Ct);
        Assert.Equal(2, _told.Count);
    }

    [Fact]
    public async Task Source_is_used_even_if_the_master_cannot_be_told()
    {
        using var release = Release("1.0.0");
        var sources = Sources(release.Trust);
        _masterAnswers = false;
        await sources.AddAsync("ci", Repository, Ct, preReleases: true);
        Assert.Equal($"Added ci, {All}.", Assert.Single(_terminal.Lines, l => !l.StartsWith("There is no release", StringComparison.Ordinal)));

        (_masterAnswers, _masterRefuses) = (true, true);
        await sources.UseAsync("ci", Ct);
        Assert.EndsWith("It is too old.", _terminal.Lines[^1], StringComparison.Ordinal);
        Assert.Equal(0, await Create(release.Trust).UpgradeAsync(null, release.Folder, [], Ct));
        Assert.Equal(All, new CliSettings(_root).ReadSource());
        Assert.Empty(_told);
    }

    [Fact]
    public async Task Source_is_neither_added_twice_nor_removed_while_others_would_be_left_unused()
    {
        using var release = Release("2.0.0");
        var sources = Sources(release.Trust);
        var empty = Path.Combine(_root, "empty");
        await sources.AddAsync("local", empty, Ct);
        Assert.StartsWith("There is no release yet", _terminal.Lines[^1], StringComparison.Ordinal);

        await Assert.ThrowsAsync<CliException>(() => sources.AddAsync("LOCAL", release.Folder, Ct));
        await Assert.ThrowsAsync<CliException>(() => sources.AddAsync("again", empty, Ct));
        await Assert.ThrowsAsync<CliException>(() => sources.AddAsync("a/b", release.Folder, Ct));

        await sources.AddAsync("other", release.Folder, Ct);
        await Assert.ThrowsAsync<CliException>(() => sources.RemoveAsync("local", Ct));
        await sources.RemoveAsync("other", Ct);
        await sources.RemoveAsync("local", Ct);
        Assert.Empty(new CliSettings(_root).ReadSources());
        Assert.Null(new CliSettings(_root).ReadSource());
    }

    [Fact]
    public async Task Source_of_before_there_were_names_gets_one_and_stays_in_use()
    {
        using var release = Release("2.0.0");
        Write("cli.json", $$"""{ "source": "{{All}}" }""");

        await Sources(release.Trust).AddAsync("local", release.Folder, Ct);

        var settings = new CliSettings(_root);
        Assert.Equal([new NamedSource("github", All), new NamedSource("local", release.Folder)], settings.ReadSources());
        Assert.Equal(All, settings.ReadSource());
    }

    [Fact]
    public void Installing_copies_the_command_and_remembers_where_versions_come_from()
    {
        using var release = Release("1.0.0");
        var target = Path.Combine(_root, "installed", "Cli");
        Write("installed/Cli/program.txt", "0.9.0");
        Write("installed/Cli/gone.txt", "old");

        Create(release.Trust).Install(target, All);

        Assert.Equal("1.0.0", Read("installed/Cli/program.txt"));
        Assert.Equal("only in the old one", Read("installed/Cli/worker/gone.txt"));
        Assert.False(File.Exists(Path.Combine(target, "gone.txt")));
        Assert.Equal("1.0.0", Read("Cli/program.txt"));
        Assert.Equal(All, new CliSettings(_root).ReadSource());
        Assert.Throws<CliException>(() => Create(release.Trust).Install(Folder, null));
    }

    private async Task<CliException> RefusedAsync(TestRelease release, ReleaseTrust trust, string? version = null)
    {
        var refused = await Assert.ThrowsAsync<CliException>(() => Create(trust).UpgradeAsync(version, release.Folder, [], Ct));
        Assert.Equal("1.0.0", Read("Cli/program.txt"));
        Assert.Empty(_next.Runs);
        return refused;
    }

    private UpgradeCommands Create(ReleaseTrust trust, string version = "1.0.0")
    {
        var command = new InstalledCommand(Folder, version);
        var place = new MasterPlace(Path.Combine(_root, "programs"), Path.Combine(_root, "data")) { VersionOf = File.ReadAllText };
        var master = new MasterCommands(_terminal, _elevation, place, version, "me");
        var dashboard = new DashboardInstaller(_terminal, _next, "herdr-app", Home);
        Task<string?> AnswerAsync(CancellationToken cancellationToken) => Task.FromResult<string?>("1.0.0+abc");
        using var client = new MasterClient(new Uri("http://localhost:1"), new MasterKey(Path.Combine(_root, "none")));
        var points = new RestorePointCommands(
            _terminal, _next, command, Store, client, client, master, new WorkerRestore(_next, _terminal), dashboard, AnswerAsync, TimeProvider.System);
        return new(_terminal, _next, command, new CliSettings(_root), trust, _gitHub.Http, AnswerAsync, master, dashboard, points, MasterSource());
    }

    private SourceCommands Sources(ReleaseTrust trust) => new(_terminal, new CliSettings(_root), trust, _gitHub.Http, MasterSource());

    private MasterSource MasterSource() => new(
        _terminal,
        new CliSettings(_root),
        _gitHub.Http,
        _ => Task.FromResult(_masterAnswers ? "1.0.0+abc" : null),
        (source, _) =>
        {
            if (_masterRefuses)
            {
                throw new CliException("It is too old.");
            }

            _told.Add(source);
            return Task.CompletedTask;
        });

    private RestorePointStore Store => new(Path.Combine(_root, "restore-point"));

    private static TestRelease Release(string version)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("program.txt").Open()))
        {
            writer.Write(version);
        }

        return new TestRelease(version, new Dictionary<string, byte[]> { [ReleaseManifest.Cli] = stream.ToArray() });
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(_root, path));

    private void Write(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private sealed class FakeElevation : IElevation
    {
        public List<IReadOnlyList<string>> Runs { get; } = [];

        public string? Failure { get; set; }

        public Task RunAsync(IReadOnlyList<string> arguments, Action<string> report, CancellationToken cancellationToken)
        {
            Runs.Add(arguments);
            return Failure is null ? Task.CompletedTask : throw new CliException(Failure);
        }
    }

    /// <summary>Notes how the next version of the command is run.</summary>
    private sealed class NextCommand : IPrograms
    {
        public List<IReadOnlyList<string>> Runs { get; } = [];

        public int ExitCode { get; set; }

        public Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Runs.Add(arguments);
            return Task.FromResult(ExitCode);
        }

        public Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(program);

        public Task<ProgramResult> RunWithInputAsync(
            string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(program);
    }

    /// <summary>A repository on GitHub: its list of releases, and the files of some from folders.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public FakeGitHub() => Http = new HttpClient(this, disposeHandler: false);

        public HttpClient Http { get; }

        public Dictionary<string, string> Folders { get; } = [];

        public List<string> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add(path);
            if (path == "/repos/acme/skipestro/releases")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        [{"tag_name":"release-1.0.0","prerelease":true},{"tag_name":"v9.0.0","prerelease":true},{"tag_name":"release-0.9.0","prerelease":true},
                         {"tag_name":"release-1.10.0","prerelease":true},{"tag_name":"release-2.0.0","prerelease":true}]
                        """,
                        System.Text.Encoding.UTF8,
                        "application/json"),
                };
            }

            var parts = path.Split('/');
            return Folders.TryGetValue(parts[^2], out var folder)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(folder, parts[^1]), cancellationToken)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Http.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
