using System.Diagnostics;
using System.Text.Json.Nodes;
using AgentSwarm.Master.Updates;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class MasterUpdatesTests : IDisposable
{
    private readonly TestRelease _release = new("2.0.0");
    private readonly MasterOptions _options = new();
    private readonly FakeUpdater _updater = new();
    private readonly HttpClient _http = new();
    private readonly string _status = Path.Combine(Path.GetTempPath(), $"agentswarm-status-{Guid.NewGuid():N}.json");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MasterUpdatesTests() => (_options.Releases.Source, _options.Releases.StatusPath) = (_release.Folder, _status);

    public void Dispose()
    {
        _http.Dispose();
        _release.Dispose();
        File.Delete(_status);
    }

    [Fact]
    public async Task Newer_release_is_offered_and_the_updater_started_for_it()
    {
        using var updates = Create("1.0.0+abc");
        await updates.LookAsync(Ct);
        Assert.Equal(new MasterUpdateView("1.0.0+abc", "2.0.0", false, null, null, null, HerdrMod.Revision), updates.View());

        Assert.Contains("not 1.5.0", await updates.StartAsync("1.5.0", Ct), StringComparison.Ordinal);
        Assert.Equal(0, _updater.Starts);
        Assert.Null(await updates.StartAsync("2.0.0", Ct));
        Assert.Null(await updates.StartAsync(null, Ct));
        Assert.Equal(1, _updater.Starts);

        new UpdaterStatus("2.0.0", "Installing", null, DateTimeOffset.UtcNow).Write(_status);
        Assert.Equal(new MasterUpdateView("1.0.0+abc", "2.0.0", true, "Installing", null, null, HerdrMod.Revision), updates.View());
    }

    [Theory]
    [InlineData("2.0.0", "Failed", "Broken.", "Broken.")]
    [InlineData("", "Failed", "Unreadable.", "Unreadable.")]
    [InlineData("2.0.0", "Installing", null, "It was cut short: Installing.")]
    [InlineData("1.9.0", "Failed", "Of a release before.", null)]
    public async Task What_the_updater_failed_with_is_told(string version, string step, string? error, string? told)
    {
        using var updates = Create("1.0.0");
        new UpdaterStatus(version, step, error, DateTimeOffset.UtcNow).Write(_status);

        await updates.LookAsync(Ct);

        Assert.Equal(told, updates.View().Error);
    }

    [Fact]
    public async Task What_an_update_left_undone_is_told_by_the_new_version()
    {
        using var updates = Create("2.0.0+abc");
        new UpdaterStatus("2.0.0", "Failed", "The command is in use.", DateTimeOffset.UtcNow).Write(_status);
        await updates.LookAsync(Ct);

        Assert.Null(updates.View().Error);
        Assert.Contains("The command is in use.", updates.View().Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Installed_mod_has_the_revision_of_its_files()
    {
        var home = CreateHerdrHome("{}");
        try
        {
            await InstallModAsync(home);

            Assert.Equal(HerdrMod.Revision, (await File.ReadAllTextAsync(Path.Combine(home, "mods", "projects", "revision.txt"), Ct)).Trim());
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Installing_the_mod_puts_the_workers_last_into_an_existing_layout_once()
    {
        var home = CreateHerdrHome(
            """
            { "title": "Mine", "children": [
              { "id": "sidebar", "children": [{ "id": "sidebar-lists", "children": [{ "id": "projects" }, { "id": "agents" }] }] },
              { "id": "work", "children": [] }] }
            """);
        try
        {
            await InstallModAsync(home);
            await InstallModAsync(home);

            var layout = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(home, "layouts", "projects.json"), Ct))!;
            var lists = layout["children"]![0]!["children"]![0]!["children"]!.AsArray();
            Assert.Equal(["projects", "agents", "workers"], lists.Select(l => (string)l!["id"]!));
            Assert.Equal("workers", (string)lists[2]!["content"]!["props"]!["view"]!);
            Assert.Equal("Mine", (string)layout["title"]!);
            Assert.Empty(layout["children"]![1]!["children"]!.AsArray());
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Nothing_is_offered_without_a_newer_release_that_can_be_trusted()
    {
        using var same = Create("2.0.0+abc");
        Assert.Equal("There is no newer release.", await same.StartAsync(null, Ct));
        Assert.Null(same.View().Error);

        using var other = new TestRelease("2.0.0");
        using var distrusting = Create("1.0.0", other.Trust);
        Assert.Contains("not signed", await distrusting.StartAsync(null, Ct), StringComparison.Ordinal);

        _options.Releases.Source = "http://releases.example/agentswarm";
        using var insecure = Create("1.0.0");
        Assert.Contains("over https", await insecure.StartAsync(null, Ct), StringComparison.Ordinal);

        _options.Releases.Source = "";
        using var none = Create("1.0.0");
        Assert.Contains("Master:Releases:Source", await none.StartAsync(null, Ct), StringComparison.Ordinal);
        Assert.Equal(0, _updater.Starts);
    }

    // With the layout there, the script needs no Herdr.
    private static string CreateHerdrHome(string layout)
    {
        var home = Directory.CreateTempSubdirectory("agentswarm-herdr-").FullName;
        Directory.CreateDirectory(Path.Combine(home, "mods"));
        Directory.CreateDirectory(Path.Combine(home, "layouts"));
        File.WriteAllText(Path.Combine(home, "layouts", "projects.json"), layout);
        return home;
    }

    private static async Task InstallModAsync(string home)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "AgentSwarm.slnx")))
        {
            root = root.Parent;
        }

        using var process = Process.Start(new ProcessStartInfo(
            "pwsh", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root.FullName, "deploy", "install-herdr-mod.ps1"), "-AppHome", home])
        { RedirectStandardOutput = true })!;
        await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
    }

    private MasterUpdates Create(string current, ReleaseTrust? trust = null) => new(
        Options.Create(_options), trust ?? _release.Trust, _updater, _http, TimeProvider.System, NullLogger<MasterUpdates>.Instance)
    {
        Current = current,
    };

    private sealed class FakeUpdater : IUpdaterService
    {
        public int Starts { get; private set; }

        public bool IsRunning => Starts > 0;

        public string? Start()
        {
            Starts++;
            return null;
        }
    }
}
