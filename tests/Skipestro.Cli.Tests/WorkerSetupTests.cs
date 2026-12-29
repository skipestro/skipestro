using System.Text.Json.Nodes;
using Skipestro.Cli.Components;
using Skipestro.Contracts;

namespace Skipestro.Cli.Tests;

/// <summary>Brings a worker to its description with the real script for its machine, run here on folders of the test's own.</summary>
public sealed class WorkerSetupTests : IDisposable
{
    private const string Id = "laptop-7";
    private const string Tool =
        """
        {
          "parameters": {
            "size": { "default": "small", "setting": "Tool:Size" },
            "name": { "description": "Its name" },
            "token": { "description": "Its token", "secret": true, "setting": "Tool:Token" }
          },
          "detect": ["Old:Tool"]
        }
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("cli setup ").FullName;
    private readonly FakeTerminal _terminal = new() { Secret = "s3cret" };
    private readonly FakeMachine _machine;
    private readonly FakeMaster _master;
    private readonly ComponentLibrary _library;
    private readonly WorkerDescriptions _descriptions;
    private readonly WorkerSetup _setup;

    public WorkerSetupTests()
    {
        _machine = new FakeMachine { Installed = true, Running = true, LocalAppData = _root };
        _master = new FakeMaster(_machine);
        _master.Tunnels[Id] = new TunnelInfo(Id, "agent@laptop", [], [], "Connected", DateTimeOffset.UtcNow, null);
        _library = new ComponentLibrary(new MemoryStore(), new ComponentKeys(Path.Combine(_root, "home")));
        _descriptions = new WorkerDescriptions(Path.Combine(_root, "home"));
        _setup = new WorkerSetup(_terminal, new WorkerMachine(_machine, _terminal), _master, _library, _descriptions, TimeSpan.FromSeconds(1));
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "start.ps1"), "# run.ps1");
        WriteSettings("""{ "Old": { "Tool": "yes" }, "Agents": {} }""");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Installed => Path.Combine(_root, "Skipestro", "Worker");

    private string Log => Path.Combine(_root, "log.txt");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Component_is_installed_changed_and_removed_again()
    {
        await PublishAsync("tool", Tool, install: "@{ Tool = @{ Path = 'C:/tool' }; Old = $null } | ConvertTo-Json | Set-Content settings.json");
        Describe("""{ "tool": { "name": "one" } }""", "app", "docs");
        _descriptions.Save(Id, _descriptions.Read(Id) with { Workspaces = ["shop"] });

        await _setup.PlanAsync(Id, Ct);
        Assert.Equal(["  + tool, asks for token", "  + repository docs", "  + workspace shop"], _terminal.Lines[^3..]);
        Assert.Empty(_machine.Steps);

        await ApplyAsync();
        Assert.Equal([$"stop {Id}", $"start {Id}"], _machine.Steps);
        var settings = ReadSettings();
        Assert.Equal("""{"Size":"small","Token":"s3cret","Path":"C:/tool"}""", settings["Tool"]!.ToJsonString());
        Assert.Null(settings["Old"]);
        Assert.Equal(["app", "docs"], settings["Worker"]!["Repositories"]!.AsObject().Select(r => r.Key).Order());
        Assert.Equal("""["shop"]""", settings["Worker"]!["Workspaces"]!.ToJsonString());
        Assert.Equal(["install one small"], await File.ReadAllLinesAsync(Log, Ct));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.Combine(Installed, "data", "components"), "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("s3cret", StringComparison.Ordinal));

        // Nothing to do, so the worker is left alone.
        _machine.Steps.Clear();
        await ApplyAsync();
        Assert.Empty(_machine.Steps);

        // The secret that is there stays without a question.
        _terminal.Secret = "";
        Describe("""{ "tool": { "name": "two", "size": "big" } }""", "app");
        await ApplyAsync();
        settings = ReadSettings();
        Assert.Equal(("big", "s3cret"), ((string?)settings["Tool"]!["Size"], (string?)settings["Tool"]!["Token"]));
        Assert.Equal("app", Assert.Single(settings["Worker"]!["Repositories"]!.AsObject()).Key);
        Assert.Empty(settings["Worker"]!["Workspaces"]!.AsArray());

        // A person's own setting goes with what says that the component is there.
        settings["Old"] = new JsonObject { ["Tool"] = new JsonObject { ["Extra"] = "mine" }, ["Other"] = "stays" };
        await File.WriteAllTextAsync(Path.Combine(Installed, "appsettings.json"), settings.ToJsonString(), Ct);
        Describe("{}", "app");
        await ApplyAsync(new ApplyOptions(Yes: true, Purge: true));
        Assert.Null(ReadSettings()["Tool"]);
        Assert.Equal("""{"Other":"stays"}""", ReadSettings()["Old"]!.ToJsonString());
        Assert.False(Directory.Exists(Path.Combine(Installed, "data", "components", "tool")));
        Assert.Equal(["install one small", "install two big", "uninstall 1"], await File.ReadAllLinesAsync(Log, Ct));
    }

    [Fact]
    public async Task Component_that_was_there_before_is_not_uninstalled()
    {
        await PublishAsync("tool", """{ "parameters": { "size": { "default": "small", "setting": "Tool:Size" } } }""", check: "'{}'");
        Describe("""{ "tool": {} }""", "app");
        await ApplyAsync();

        Describe("{}", "app");
        await _setup.PlanAsync(Id, Ct);
        Assert.Contains("was there before", _terminal.Lines[^1], StringComparison.Ordinal);
        await ApplyAsync();

        Assert.DoesNotContain(await File.ReadAllLinesAsync(Log, Ct), l => l.StartsWith("uninstall", StringComparison.Ordinal));
        Assert.Null(ReadSettings()["Tool"]);
    }

    [Fact]
    public async Task Component_that_goes_down_with_the_worker_still_counts_as_there_before()
    {
        var engine = Path.Combine(_root, "engine");
        await File.WriteAllTextAsync(engine, "", Ct);
        _master.Stopped = () => File.Delete(engine);
        await PublishAsync("tool", "{}", check: $"@{{ problem = (Test-Path {RemoteScripts.Quote(engine)}) ? $null : 'down' }} | ConvertTo-Json");
        await PublishAsync("other", "{}", check: "@{ problem = 'missing' } | ConvertTo-Json");
        Describe("""{ "tool": {}, "other": {} }""", "app");
        await ApplyAsync();

        Describe("{}", "app");
        await _setup.PlanAsync(Id, Ct);

        Assert.Equal(["  - other", "  - tool (was there before, so only its settings go)"], _terminal.Lines[^2..]);
        Assert.False(Directory.Exists(Path.Combine(Installed, "component.check")));
    }

    [Fact]
    public async Task Failed_installation_starts_the_worker_again_and_is_repeated()
    {
        await PublishAsync("tool", "{}", install: "throw 'no space'");
        Describe("""{ "tool": {} }""", "app");

        var failed = await Assert.ThrowsAsync<WorkerMachineException>(() => ApplyAsync());

        Assert.Contains("'tool' on agent@laptop: its install.ps1 failed", failed.Message, StringComparison.Ordinal);
        Assert.Contains(_terminal.Lines, l => l.Contains("no space", StringComparison.Ordinal));
        Assert.True(_machine.Running);
        await _setup.PlanAsync(Id, Ct);
        Assert.Equal("  ~ tool (its installation did not finish)", _terminal.Lines[^1]);
    }

    [Fact]
    public async Task What_an_administrator_has_to_do_is_told()
    {
        await PublishAsync("tool", "{}", install: "exit 10");
        Describe("""{ "tool": {} }""", "app");

        var failed = await Assert.ThrowsAsync<CliException>(() => ApplyAsync());

        Assert.Contains($"skipestro components prepare tool --worker {Id}", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_with_a_task_is_closed_only_when_told_to()
    {
        await PublishAsync("tool", "{}");
        Describe("""{ "tool": {} }""", "app");
        _master.State = "Busy";

        await Assert.ThrowsAsync<CliException>(() => ApplyAsync());
        Assert.Empty(_machine.Steps);

        await ApplyAsync(new ApplyOptions(Yes: true, Now: true));
        Assert.Equal([$"stop {Id}", $"start {Id}"], _machine.Steps);
    }

    [Fact]
    public async Task Nothing_is_closed_or_changed_without_a_needed_secret()
    {
        await PublishAsync("tool", Tool);
        Describe("""{ "tool": { "name": "one" } }""", "app");
        _terminal.Interactive = false;

        var refused = await Assert.ThrowsAsync<CliException>(() => ApplyAsync());

        Assert.Contains("needs 'token'", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_machine.Steps);
        Assert.False(File.Exists(Log));
    }

    [Theory]
    [InlineData("""{ "other": {} }""", "No component 'other' is published")]
    [InlineData("""{ "tool": { "name": "one", "sise": "big" } }""", "has no parameter 'sise'")]
    [InlineData("""{ "tool": { "name": "one", "token": "x" } }""", "is a secret")]
    public async Task Description_with_a_mistake_is_refused(string components, string problem)
    {
        await PublishAsync("tool", Tool);
        Describe(components, "app");

        var refused = await Assert.ThrowsAsync<CliException>(() => ApplyAsync());

        Assert.Contains(problem, refused.Message, StringComparison.Ordinal);
        Assert.Empty(_machine.Steps);
    }

    [Fact]
    public async Task Exported_description_has_what_a_worker_was_set_up_with_before()
    {
        await PublishAsync("tool", Tool);
        await PublishAsync("other", "{}");
        WriteSettings("""{ "Old": { "Tool": "yes" }, "Tool": { "Size": "big", "Token": "" } }""");

        await _setup.ExportAsync(Id, force: false, Ct);

        var description = _descriptions.Read(Id);
        Assert.Equal(("agent@laptop", "app"), (description.Target, Assert.Single(description.Repositories)));
        var (name, parameters) = Assert.Single(description.Components);
        Assert.Equal(("tool", "big"), (name, Assert.Single(parameters).Value));
        await Assert.ThrowsAsync<CliException>(() => _setup.ExportAsync(Id, force: false, Ct));

        // What nobody can tell is asked for; a token that was left empty counts as missing.
        _terminal.Answer = "one";
        await ApplyAsync();
        Assert.Equal("one", _descriptions.Read(Id).Components["tool"]["name"]);
        Assert.Equal("s3cret", (string?)ReadSettings()["Tool"]!["Token"]);
    }

    [Fact]
    public async Task Plan_tells_when_a_worker_comes_to_take_everything_and_when_it_no_longer_does()
    {
        await PublishAsync("tool", Tool);
        Describe("{}");
        await _setup.PlanAsync(Id, Ct);
        Assert.Equal(["  - repository app", "  ! takes tasks on everything in the catalog, whatever is added to it"], _terminal.Lines[^2..]);

        await ApplyAsync();
        Assert.Empty(ReadSettings()["Worker"]!["Repositories"]!.AsObject());

        Describe("{}", "docs");
        await _setup.PlanAsync(Id, Ct);
        Assert.Equal(["  + repository docs", "  ! takes tasks on nothing else any more"], _terminal.Lines[^2..]);
    }

    [Fact]
    public async Task Edited_worker_keeps_the_parameters_of_what_stays_and_is_brought_to_the_choice()
    {
        await PublishAsync("tool", Tool);
        await PublishAsync("other", "{}");
        Describe("""{ "tool": { "name": "one" }, "gone": {} }""", "app", "old");
        _terminal.Chosen["Components"] = ["other", "tool"];
        _terminal.Chosen["Repositories"] = ["app", "docs"];
        _terminal.Chosen["Workspaces"] = ["shop"];
        _machine.Reported = [new WorkerComponent("tool", WorkerComponent.ToolKind), new WorkerComponent("other", WorkerComponent.ToolKind)];

        await _setup.EditAsync(Id, new ApplyOptions(Yes: true), Ct);

        Assert.Equal([new Choice("app", Selected: true), new Choice("docs"), new Choice("old", "not in the master's catalog", true)], _terminal.Lists[0]);
        Assert.Equal([("other", false), ("tool", true), ("gone", true)], _terminal.Lists[2].Select(c => (c.Name, c.Selected)));
        var description = _descriptions.Read(Id);
        Assert.Equal(["app", "docs"], description.Repositories);
        Assert.Equal(["shop"], description.Workspaces);
        Assert.Equal(["other", "tool"], description.Components.Keys);
        Assert.Equal("one", description.Components["tool"]["name"]);
        Assert.NotNull(ReadSettings()["Worker"]!["Repositories"]!["docs"]);
        Assert.Contains("install one small", await File.ReadAllTextAsync(Log, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_is_left_as_it_is_when_nobody_is_there_to_choose()
    {
        Describe("{}", "app");
        _terminal.Interactive = false;

        var refused = await Assert.ThrowsAsync<CliException>(() => _setup.EditAsync(Id, new ApplyOptions(), Ct));

        Assert.Contains("nobody to choose", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_machine.Steps);
    }

    private async Task ApplyAsync(ApplyOptions? options = null)
    {
        _machine.Reported = [new WorkerComponent("tool", WorkerComponent.ToolKind)];
        await _setup.ApplyAsync(Id, options ?? new ApplyOptions(Yes: true), Ct);
    }

    private async Task PublishAsync(string name, string definition, string install = "", string? check = null)
    {
        var source = Path.Combine(_root, "source");
        var folder = Directory.CreateDirectory(Path.Combine(source, name)).FullName;
        var log = RemoteScripts.Quote(Log);
        await File.WriteAllTextAsync(Path.Combine(folder, "component.json"), definition, Ct);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "install.ps1"),
            $"$p = Get-Content parameters.json -Raw | ConvertFrom-Json\nAdd-Content {log} \"install $($p.name) $($p.size)\"\n{install}",
            Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "uninstall.ps1"), $"Add-Content {log} \"uninstall $env:SKIPESTRO_PURGE\"", Ct);
        if (check is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "check.ps1"), check, Ct);
        }

        await _library.PublishAsync(ComponentPackage.ReadAll(source), DateTimeOffset.UtcNow, _ => { }, Ct);
    }

    private void Describe(string components, params string[] repositories)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_descriptions.PathOf(Id))!);
        File.WriteAllText(
            _descriptions.PathOf(Id),
            $$"""{ "target": "agent@laptop", "repositories": [{{string.Join(',', repositories.Select(r => $"\"{r}\""))}}], "components": {{components}} }""");
    }

    private void WriteSettings(string further)
    {
        var settings = JsonNode.Parse(further)!.AsObject();
        settings["Worker"] = new JsonObject
        {
            ["Id"] = Id,
            ["DatabasePath"] = Path.Combine(Installed, "data", "worker.db"),
            ["Repositories"] = new JsonObject { ["app"] = new JsonObject() },
        };
        File.WriteAllText(Path.Combine(Installed, "appsettings.json"), settings.ToJsonString());
    }

    private JsonObject ReadSettings() => JsonNode.Parse(File.ReadAllText(Path.Combine(Installed, "appsettings.json")))!.AsObject();
}
