using AgentSwarm.Contracts;
using AgentSwarm.Worker.Components;

namespace AgentSwarm.Worker.Tests;

public sealed class ComponentCheckerTests : IDisposable
{
    private readonly TestComponents _components = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _components.Dispose();

    [Fact]
    public async Task Component_is_what_its_check_says()
    {
        _components.Add("docker", "@{ version = '28.3'; environment = @{ DOCKER_HOST = 'tcp://here'; PORT = 1 } } | ConvertTo-Json");
        _components.Add("gpu", "@{ problem = 'no driver'; environment = @{ GPU = '0' } } | ConvertTo-Json");
        _components.Add("net-internal");
        using var checker = _components.Checker();

        var found = await checker.CheckAsync(Ct);

        Assert.Equal(
            [Tool("docker", version: "28.3"), Tool("gpu", problem: "no driver"), Tool("net-internal")],
            found);

        // What is not ready adds no variables.
        var environment = await checker.GetEnvironmentAsync(Ct);
        Assert.Equal([("DOCKER_HOST", "tcp://here"), ("PORT", "1")], environment.Select(v => (v.Key, v.Value)).Order());
    }

    [Theory]
    [InlineData("throw 'the daemon is off'", "its check.ps1 failed with exit code 1: the daemon is off")]
    [InlineData("exit 3", "its check.ps1 failed with exit code 3")]
    [InlineData("'all is well'", "its check.ps1 did not answer with a JSON object")]
    [InlineData("$null = 1", "its check.ps1 did not answer with a JSON object")]
    public async Task Component_whose_check_does_not_answer_is_not_ready(string script, string problem)
    {
        _components.Add("docker", script);
        using var checker = _components.Checker();

        Assert.Equal(Tool("docker", problem: problem), Assert.Single(await checker.CheckAsync(Ct)));
    }

    [Fact]
    public async Task Check_that_hangs_is_stopped_and_the_component_not_ready()
    {
        _components.Add("docker", "Start-Sleep -Seconds 120");
        using var checker = _components.Checker(timeout: TimeSpan.FromSeconds(1));

        Assert.Equal("its check.ps1 did not finish within 1 s", Assert.Single(await checker.CheckAsync(Ct)).Problem);
    }

    [Fact]
    public async Task Folders_that_are_no_components_are_left_out()
    {
        _components.Add("My Tool");
        _components.Add(OperatingSystem.IsWindows() ? "windows" : "linux");
        Directory.CreateDirectory(Path.Combine(_components.Folder, "empty"));
        using var checker = _components.Checker();

        Assert.Empty(await checker.CheckAsync(Ct));
    }

    [Fact]
    public async Task Variable_set_by_a_person_wins_and_is_there_before_any_other_check()
    {
        _components.Add("docker", "@{ environment = @{ DOCKER_HOST = 'tcp://component' } } | ConvertTo-Json");
        using var checker = _components.Checker(new HcOptions { Environment = { ["DOCKER_HOST"] = "tcp://person", ["OTHER"] = "x" } });

        Assert.Equal(new Dictionary<string, string> { ["DOCKER_HOST"] = "tcp://person" }, await checker.GetEnvironmentAsync(Ct));
    }

    [Fact]
    public async Task Icon_is_named_by_its_hash_and_one_that_is_none_left_out()
    {
        const string Svg = "<svg xmlns='http://www.w3.org/2000/svg'/>";
        _components.Add("broken");
        _components.Add("docker", "@{ problem = 'off' } | ConvertTo-Json");
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "broken", "icon.svg"), "<html/>", Ct);
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "docker", "icon.svg"), Svg, Ct);
        using var checker = _components.Checker();

        var found = await checker.CheckAsync(Ct);

        Assert.Equal([Tool("broken"), Tool("docker", problem: "off") with { Icon = ComponentIcon.Hash(Svg) }], found);
        Assert.Equal([(ComponentIcon.Hash(Svg), Svg)], checker.Icons.Select(i => (i.Key, i.Value)));
        Assert.Equal(ComponentIcon.Hash(Svg), ComponentChecker.Join([WorkerComponent.Agent("docker")], found)[0].Icon);
    }

    [Fact]
    public async Task Installed_tools_are_told_of_without_checking_them()
    {
        _components.Add("chrome", "throw 'not to be run'");
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "chrome", "usage.md"), "Headless only.\n", Ct);
        _components.Add("empty");
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "empty", "component.json"), "{}", Ct);
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "empty", "usage.md"), "\n", Ct);
        _components.Add("odd");
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "odd", "component.json"), "no JSON", Ct);
        _components.Add("My Tool");
        using var checker = _components.Checker();

        Assert.Equal(
            [new InstalledTool("chrome", "For tests", "Headless only."), new InstalledTool("empty"), new InstalledTool("odd")],
            checker.ReadInstalled());
    }

    [Fact]
    public void Component_named_as_an_agent_is_its_program()
    {
        var joined = ComponentChecker.Join(
            [WorkerComponent.Agent("claude", "API key"), WorkerComponent.Agent("qwen", problem: "no model")],
            [Tool("claude", "2.1", "it is broken"), Tool("docker"), Tool("qwen", "0.31")]);

        Assert.Equal(
            [
                new WorkerComponent("claude", WorkerComponent.AgentKind, "2.1", "API key", "it is broken"),
                new WorkerComponent("qwen", WorkerComponent.AgentKind, "0.31", null, "no model"),
                Tool("docker"),
            ],
            joined.Where(c => c.Kind != WorkerComponent.PlatformKind));
    }

    private static WorkerComponent Tool(string name, string? version = null, string? problem = null) =>
        new(name, WorkerComponent.ToolKind, version, "For tests", problem);
}
