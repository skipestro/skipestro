using System.Text.Json.Nodes;
using AgentSwarm.HerdrMods;

namespace AgentSwarm.Cli.Tests;

public sealed class DashboardInstallerTests : IDisposable
{
    private const string Main =
        """
        { "title": "Main", "children": [
          { "id": "sidebar", "children": [{ "id": "search" }, { "id": "sidebar-lists", "children": [{ "id": "spaces" }, { "id": "agents" }] }] },
          { "id": "work", "children": [] }] }
        """;

    private readonly string _home = Directory.CreateTempSubdirectory("agentswarm-herdr-").FullName;
    private readonly FakeTerminal _terminal = new();
    private readonly FakeApp _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Layout => Path.Combine(_home, "layouts", "projects.json");

    private string Mod => Path.Combine(_home, "mods", "projects");

    public DashboardInstallerTests()
    {
        Directory.CreateDirectory(Path.Combine(_home, "mods"));
        Directory.CreateDirectory(Path.Combine(_home, "layouts"));
        _app = new FakeApp(Layout);
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public async Task First_installation_puts_the_projects_first_and_the_workers_last_into_a_copy_of_the_main_layout()
    {
        await InstallAsync();

        Assert.Equal(["do layout.clone --name main --as projects"], _app.Runs);
        Assert.Equal(["projects", "spaces", "agents", "workers"], await ListsAsync());
        Assert.Equal("Projects", (string?)(await LayoutAsync())["title"]);
        Assert.Equal(HerdrMod.Revision, (await File.ReadAllTextAsync(Path.Combine(Mod, "revision.txt"), Ct)).Trim());
        Assert.Contains("mod.json", HerdrMod.Files.Select(f => f.Key));
        foreach (var (name, text) in HerdrMod.Files)
        {
            Assert.Equal(text, await File.ReadAllTextAsync(Path.Combine(Mod, name), Ct));
        }
    }

    [Fact]
    public async Task Installing_again_writes_only_what_differs_and_leaves_the_rest_of_the_folder_alone()
    {
        await InstallAsync();
        var (main, board, own) = (Path.Combine(Mod, "main.js"), Path.Combine(Mod, "board.js"), Path.Combine(Mod, "own.txt"));
        var before = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(main, before);
        await File.WriteAllTextAsync(board, "old", Ct);
        await File.WriteAllTextAsync(own, "mine", Ct);
        var layout = await File.ReadAllTextAsync(Layout, Ct);

        await InstallAsync();

        Assert.Equal(before, File.GetLastWriteTimeUtc(main));
        Assert.NotEqual("old", await File.ReadAllTextAsync(board, Ct));
        Assert.Equal("mine", await File.ReadAllTextAsync(own, Ct));
        Assert.Equal(layout, await File.ReadAllTextAsync(Layout, Ct));
        Assert.Single(_app.Runs);
        _terminal.Lines.Clear();
        await InstallAsync();
        Assert.Contains("up to date", _terminal.Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workers_are_put_last_into_a_layout_from_before_them()
    {
        await File.WriteAllTextAsync(Layout, Main.Replace("Main", "Mine · моя", StringComparison.Ordinal), Ct);

        await InstallAsync();

        Assert.Empty(_app.Runs);
        Assert.Equal(["spaces", "agents", "workers"], await ListsAsync());
        Assert.Contains("Mine · моя", await File.ReadAllTextAsync(Layout, Ct), StringComparison.Ordinal);
        Assert.Empty((await LayoutAsync())["children"]![1]!["children"]!.AsArray());
    }

    [Fact]
    public async Task Layout_without_a_side_bar_is_left_as_it_is()
    {
        await File.WriteAllTextAsync(Layout, """{ "title": "Mine" }""", Ct);

        await InstallAsync();

        Assert.Equal("""{ "title": "Mine" }""", await File.ReadAllTextAsync(Layout, Ct));
        Assert.Contains("by hand", _terminal.Lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_keeps_it_from_being_installed_is_told()
    {
        _app.Running = false;
        Assert.Contains("is the app running?", (await Assert.ThrowsAsync<CliException>(InstallAsync)).Message, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Layout, "{", Ct);
        Assert.Contains("cannot be read", (await Assert.ThrowsAsync<CliException>(InstallAsync)).Message, StringComparison.Ordinal);

        Directory.Delete(Path.Combine(_home, "mods"), recursive: true);
        Assert.Contains("No Herdr app", (await Assert.ThrowsAsync<CliException>(InstallAsync)).Message, StringComparison.Ordinal);
    }

    private Task InstallAsync() => new DashboardInstaller(_terminal, _app, "herdr-app", _home).InstallAsync(Ct);

    private async Task<JsonNode> LayoutAsync() => JsonNode.Parse(await File.ReadAllTextAsync(Layout, Ct))!;

    private async Task<IEnumerable<string>> ListsAsync() =>
        (await LayoutAsync())["children"]![0]!["children"]!.AsArray().Single(c => (string?)c!["id"] == "sidebar-lists")!["children"]!.AsArray().Select(c => (string)c!["id"]!);

    private sealed class FakeApp(string layout) : IPrograms
    {
        public bool Running { get; set; } = true;

        public List<string> Runs { get; } = [];

        public async Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Runs.Add(string.Join(' ', arguments));
            if (!Running)
            {
                return new ProgramResult(1, "", "no window");
            }

            await File.WriteAllTextAsync(layout, Main, cancellationToken);
            return new ProgramResult(0, "", "");
        }

        public Task<ProgramResult> RunWithInputAsync(
            string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
