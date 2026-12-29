using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Worker.Agents;
using Skipestro.Worker.Agents.Claude;
using Skipestro.Worker.Agents.Hc;

namespace Skipestro.Worker.Tests;

public sealed class HcAgentRuntimeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("skipestro-hc-").FullName;
    private readonly TestComponents _components = new();
    private readonly string _workDir;
    private readonly string _log;

    public HcAgentRuntimeTests()
    {
        _workDir = Directory.CreateDirectory(Path.Combine(_root, "task-1")).FullName;
        _log = Path.Combine(_root, "requests.log");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _components.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp folder.
        }
    }

    [Fact]
    public async Task Hooks_of_the_session_become_events_until_its_turn_ends()
    {
        var all = await RunAsync("success", new AgentRunRequest("claude", "Fix the bug", _workDir));

        // Usage is also read while the turn goes on, so on a slow machine it comes before the last message.
        var usage = Assert.Single(all, e => e.Type == AgentEvent.Usage);
        var events = all.Where(e => e != usage).ToList();
        Assert.Equal(AgentEvent.Result, all[^1].Type);
        Assert.Equal(
            [AgentEvent.SessionStarted, AgentEvent.ToolUse, AgentEvent.AgentMessage, AgentEvent.ToolUse, AgentEvent.AgentMessage, AgentEvent.AgentMessage, AgentEvent.Result],
            events.Select(e => e.Type));
        Assert.Equal("Write", events[1].Name);
        Assert.EndsWith("Claude needs your permission", events[2].Text, StringComparison.Ordinal);
        Assert.Contains("answer", events[4].Text, StringComparison.Ordinal);
        Assert.Equal("Готово.", events[5].Text);
        Assert.Equal(("msg_1", "claude-fake", 10L, 20L), (usage.MessageId, usage.Model, usage.InputTokens, usage.OutputTokens));
        Assert.Equal(("s-1", false), (events[^1].SessionId, events[^1].IsError));
        Assert.Equal(["terminal.list", "terminal.run", "terminal.kill", "terminal.rm"], Requests().Select(Method).Where(m => m != "terminal.get"));
    }

    [Fact]
    public async Task Session_is_started_as_the_settings_and_the_request_say()
    {
        _components.Add("postgres", "@{ environment = @{ PGPORT = '5433'; DOCKER_HOST = 'x'; FAKE_HC_MODE = 'x' } } | ConvertTo-Json");

        await RunAsync("success", new AgentRunRequest("claude", "Fix the bug", _workDir, ResumeSessionId: "s-0", Model: "haiku", Title: "A bug"));

        var run = Requests().Single(r => Method(r) == "terminal.run")["params"]!;
        var argv = run["argv"]!.AsArray().Select(a => (string)a!).ToList();
        Assert.Equal("haiku", argv[argv.IndexOf("--model") + 1]);
        Assert.Equal("s-0", argv[argv.IndexOf("--resume") + 1]);
        Assert.Equal("A bug", argv[argv.IndexOf("--name") + 1]);
        Assert.Equal("Read,Write", argv[argv.IndexOf("--allowedTools") + 1]);
        Assert.Equal(["--", "Fix the bug"], argv[^2..]);
        Assert.Equal(_workDir, (string?)run["cwd"]);
        Assert.Equal(("tcp://docker", "success"), ((string?)run["env"]!["DOCKER_HOST"], (string?)run["env"]!["FAKE_HC_MODE"]));
        Assert.Equal("5433", (string?)run["env"]!["PGPORT"]);
        Assert.Equal("task-1", (string?)run["labels"]!["herdr.tab"]);
        Assert.Equal("skipestro", (string?)run["labels"]!["herdr.space"]);
        Assert.Equal("w1", (string?)run["labels"]!["skipestro.worker"]);
        Assert.Equal("A bug", (string?)run["labels"]!["skipestro.task"]);
    }

    [Fact]
    public async Task Session_is_given_the_rules_and_the_tools_of_the_worker_as_a_file()
    {
        _components.Add("claude");
        await RunAsync("success", new AgentRunRequest("claude", "Fix the bug", _workDir));

        // The agent itself is no tool.
        Assert.Equal(AgentRules.Text, await File.ReadAllTextAsync(_log + ".system-prompt", Ct));

        _components.Add("chrome", "@{ problem = 'gone' } | ConvertTo-Json");
        await File.WriteAllTextAsync(Path.Combine(_components.Folder, "chrome", "usage.md"), "Its path is in `CHROME_BIN`.\r\n\r\nHeadless only.\r\n", Ct);
        _components.Add("docker");
        await RunAsync("success", new AgentRunRequest("claude", "Fix the bug", _workDir));

        var prompt = await File.ReadAllTextAsync(_log + ".system-prompt", Ct);
        Assert.StartsWith(AgentRules.Text, prompt, StringComparison.Ordinal);
        Assert.EndsWith("\n\n- chrome: For tests\n  Its path is in `CHROME_BIN`.\n\n  Headless only.\n- docker: For tests\n", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prompt_too_long_for_a_command_line_is_read_from_a_file()
    {
        await RunAsync("success", new AgentRunRequest("claude", new string('x', 40_000), _workDir));

        var argv = Requests().Single(r => Method(r) == "terminal.run")["params"]!["argv"]!.AsArray().Select(a => (string)a!).ToList();
        Assert.True(argv.Sum(a => a.Length) < 32_000);
        Assert.Contains(Path.Combine(argv[argv.IndexOf("--add-dir") + 1], "message.md"), argv[^1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("closed", "closed before its turn ended")]
    [InlineData("exit", "exit code 3")]
    [InlineData("stuck", "Do you trust this folder?\nNo, exit")]
    public async Task Terminal_without_a_result_is_an_error(string mode, string message)
    {
        var events = await RunAsync(mode, new AgentRunRequest("claude", "Fix the bug", _workDir));

        Assert.Equal(AgentEvent.Error, events[^1].Type);
        Assert.Contains(message, events[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_turn_is_a_result_with_an_error()
    {
        var events = await RunAsync("failure", new AgentRunRequest("claude", "Fix the bug", _workDir));

        Assert.Equal((AgentEvent.Result, true, "Not logged in"), (events[^1].Type, events[^1].IsError, events[^1].Text));
    }

    [Fact]
    public async Task Cancelling_closes_the_terminal()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var hc = Client();
        var events = new List<AgentEvent>();

        await foreach (var agentEvent in Runtime(hc, "hang").RunAsync(new AgentRunRequest("claude", "Fix the bug", _workDir), cancel.Token))
        {
            events.Add(agentEvent);
            await cancel.CancelAsync();
        }

        Assert.Equal([AgentEvent.SessionStarted, AgentEvent.Cancelled], events.Select(e => e.Type));
        Assert.Contains("terminal.kill", Requests().Select(Method));
    }

    [Fact]
    public async Task Only_terminals_of_this_worker_are_closed_as_leftovers()
    {
        await File.WriteAllTextAsync(_log + ".leftover", "w2", Ct);
        await using (var hc = Client())
        {
            await Runtime(hc, "success").CloseLeftoversAsync(Ct);
        }

        Assert.DoesNotContain("terminal.kill", Requests().Select(Method));

        await File.WriteAllTextAsync(_log + ".leftover", "w1", Ct);
        await using (var hc = Client())
        {
            await Runtime(hc, "success").CloseLeftoversAsync(Ct);
        }

        Assert.Equal("t0", (string?)Requests().Single(r => Method(r) == "terminal.kill")["params"]!["terminal"]);
    }

    [Fact]
    public async Task Dialogs_at_the_start_of_a_session_are_answered_beforehand_and_other_settings_kept()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "claude")).FullName;
        var file = Path.Combine(folder, ".claude.json");
        await File.WriteAllTextAsync(file, """{"theme":"dark","customApiKeyResponses":{"approved":["other"],"rejected":[]}}""", Ct);

        await ClaudeFolder.PrepareAsync(folder, _workDir, "sk-ant-0123456789abcdefghij", Ct);
        await ClaudeFolder.PrepareAsync(folder, _workDir, "sk-ant-0123456789abcdefghij", Ct);

        var settings = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!;
        Assert.Equal("dark", (string?)settings["theme"]);
        Assert.Equal(["other", "0123456789abcdefghij"], settings["customApiKeyResponses"]!["approved"]!.AsArray().Select(k => (string?)k));
        Assert.True((bool?)settings["projects"]![_workDir.Replace('\\', '/')]!["hasTrustDialogAccepted"]);
    }

    [Fact]
    public async Task Task_for_an_agent_that_is_not_set_up_fails()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("success", new AgentRunRequest("qwen", "Fix the bug", _workDir)));

        Assert.Contains("'qwen' is not set up", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Agent_without_its_program_or_credentials_is_not_ready()
    {
        var claude = new AgentOptions { Command = Path.Combine(_root, "claude.exe"), Environment = new() { ["ANTHROPIC_API_KEY"] = "", ["CLAUDE_CODE_OAUTH_TOKEN"] = "", [ClaudeFolder.Variable] = _root } };
        var agents = new AgentsOptions { ByName = { [ClaudeAgent.AgentName] = claude } };
        var agent = new ClaudeAgent(Options.Create(agents), NullLogger<ClaudeAgent>.Instance);

        Assert.Contains("claude.exe does not exist", agent.Check().Problem, StringComparison.Ordinal);

        File.WriteAllText(claude.Command, "");
        Assert.Contains("no credentials", agent.Check().Problem, StringComparison.Ordinal);

        claude.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = "t";
        Assert.Equal(WorkerComponent.Agent("claude", "subscription token"), agent.Check());
    }

    private async Task<List<AgentEvent>> RunAsync(string mode, AgentRunRequest request)
    {
        await using var hc = Client();
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in Runtime(hc, mode).RunAsync(request, Ct))
        {
            events.Add(agentEvent);
        }

        return events;
    }

    private HcClient Client() => new(Options.Create(HcSettings()), NullLogger<HcClient>.Instance);

    private HcOptions HcSettings() => new()
    {
        Command = "dotnet",
        Arguments = [Path.Combine(AppContext.BaseDirectory, "Skipestro.FakeHc.dll"), _log],
        StartTimeout = TimeSpan.FromSeconds(3),
        Environment = new() { ["DOCKER_HOST"] = "tcp://docker", ["FAKE_HC_MODE"] = "overridden" },
    };

    private HcAgentRuntime Runtime(HcClient hc, string mode) => new(
        hc,
        Options.Create(HcSettings()),
        [Claude(mode)],
        _components.Checker(HcSettings()),
        Options.Create(new WorkerOptions { Id = "w1" }),
        NullLogger<HcAgentRuntime>.Instance);

    private ClaudeAgent Claude(string mode)
    {
        var agents = new AgentsOptions();
        agents.ByName[ClaudeAgent.AgentName] = new AgentOptions
        {
            AllowedTools = ["Read", "Write"],
            Environment = new() { ["FAKE_HC_MODE"] = mode, [ClaudeFolder.Variable] = Path.Combine(_root, "claude") },
        };
        return new ClaudeAgent(Options.Create(agents), NullLogger<ClaudeAgent>.Instance);
    }

    private List<JsonNode> Requests() => File.ReadAllLines(_log).Select(l => JsonNode.Parse(l)!).ToList();

    private static string Method(JsonNode request) => (string)request["method"]!;
}
