using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Worker.Agents;
using Skipestro.Worker.Agents.Hc;
using Skipestro.Worker.Agents.Qwen;

namespace Skipestro.Worker.Tests;

public sealed class QwenAgentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("skipestro-qwen-").FullName;
    private readonly string _script;
    private readonly AgentOptions _options;

    public QwenAgentTests()
    {
        _script = Path.Combine(_root, "cli-entry.js");
        File.WriteAllText(_script, "");
        _options = new AgentOptions
        {
            Command = _script,
            Model = "qwen-local",
            Environment = new() { ["OPENAI_BASE_URL"] = "http://user:secret@localhost:8080/v1", [QwenAgent.FolderVariable] = Path.Combine(_root, "home") },
        };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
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
    public async Task Session_is_started_with_the_model_of_the_settings_and_settings_of_its_own()
    {
        var command = await PrepareAsync(new AgentRunRequest("qwen", "- Fix \"it\"", _root));

        Assert.Equal(["node", _script], command.Arguments.Take(2));
        Assert.Contains("--model=qwen-local", command.Arguments);
        Assert.Contains("--approval-mode=auto-edit", command.Arguments);
        Assert.Equal("--prompt-interactive=- Fix \"it\"", command.Arguments[^1]);
        Assert.DoesNotContain(command.Arguments, a => a.StartsWith("--resume", StringComparison.Ordinal));
        Assert.Equal("none", command.Environment["OPENAI_API_KEY"]);

        var settings = JsonNode.Parse(await File.ReadAllTextAsync(command.Environment["QWEN_CODE_SYSTEM_SETTINGS_PATH"], Ct))!;
        Assert.Contains("CLAUDE.md", settings["context"]!["fileName"]!.AsArray().Select(f => (string)f!));
        Assert.False((bool)settings["agents"]!["defaultBackground"]!);
        Assert.Equal(["hook", Path.Combine(_root, "events")], settings["hooks"]!["Stop"]![0]!["hooks"]![0]!["args"]!.AsArray().Select(a => (string)a!));
    }

    [Fact]
    public async Task Task_may_name_another_model_and_resume_a_session()
    {
        var command = await PrepareAsync(new AgentRunRequest("qwen", "Go on", _root, ResumeSessionId: "s-0", Model: "other"));

        Assert.Contains("--model=other", command.Arguments);
        Assert.Contains("--resume=s-0", command.Arguments);
    }

    [Fact]
    public async Task System_prompt_is_a_context_file_of_the_turn_beside_a_long_prompt()
    {
        var folders = Folders() with { Prompt = Path.Combine(_root, "prompt") };

        var command = await Agent().PrepareAsync(new AgentRunRequest("qwen", "Read it", _root), folders, Ct);

        Assert.Equal(
            [$"--include-directories={folders.SystemPrompt}", $"--include-directories={folders.Prompt}"],
            command.Arguments.Where(a => a.StartsWith("--include-directories", StringComparison.Ordinal)));
        var context = JsonNode.Parse(await File.ReadAllTextAsync(command.Environment["QWEN_CODE_SYSTEM_SETTINGS_PATH"], Ct))!["context"]!;
        Assert.True((bool)context["loadFromIncludeDirectories"]!);
        Assert.Contains(Path.GetFileName(folders.SystemPromptFile), context["fileName"]!.AsArray().Select(f => (string)f!));
    }

    [Fact]
    public void Agent_needs_its_program_a_server_and_a_model()
    {
        // Not the script: it needs node, which not every machine has.
        _options.Command = Environment.ProcessPath;

        // The address goes to the master, what it signs in with does not.
        Assert.Equal(WorkerComponent.Agent("qwen", "qwen-local at localhost:8080"), Agent().Check());

        _options.Model = null;
        Assert.Contains("no model:", Agent().Check().Problem, StringComparison.Ordinal);
        _options.Environment["OPENAI_BASE_URL"] = "localhost";
        Assert.Contains("OPENAI_BASE_URL", Agent().Check().Problem, StringComparison.Ordinal);
        _options.Command = Path.Combine(_root, "missing.js");
        var missing = AgentProgram.Find("node") is null ? "node is not on the PATH" : "missing.js does not exist";
        Assert.Contains(missing, Agent().Check().Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_written_during_the_turn_is_handed_to_the_agent_and_reported_as_read()
    {
        var events = await RunAsync("talk", new AgentRunRequest("qwen", "Fix it", _root, Messages: _ => Task.FromResult<IReadOnlyList<PersonMessage>>([new PersonMessage("p-1", "Файл \"a\".\nВсё.")])));

        // On a slow machine the first message may be whole by the time the worker looks.
        Assert.All(events.Where(e => e.Type == AgentEvent.Draft), d => Assert.Equal(("m-1", "Which"), (d.MessageId, d.Text)));
        Assert.Equal(
            [
                (AgentEvent.SessionStarted, null, null),
                (AgentEvent.AgentMessage, "m-1", "Which file?"),
                (AgentEvent.MessageRead, "p-1", null),
                (AgentEvent.AgentMessage, null, "Heard: Файл \"a\".\nВсё."),
                (AgentEvent.Result, null, "Heard: Файл \"a\".\nВсё."),
            ],
            events.Where(e => e.Type != AgentEvent.Draft).Select(e => (e.Type, e.MessageId, e.Text)));
    }

    [Fact]
    public async Task Hooks_of_the_session_become_events_until_its_turn_ends()
    {
        var events = await RunAsync("success", new AgentRunRequest("qwen", "Fix it", _root));

        var shown = events.Where(e => e.Type is AgentEvent.ToolUse or AgentEvent.AgentMessage).Select(e => e.Name ?? e.Text);
        Assert.Equal(
            ["run_shell_command", TerminalWait.Permission + "Qwen Code needs your permission to use run_shell_command", "ask_user_question", TerminalWait.Question, "Done."],
            shown);
        Assert.Equal(("u-1", "qwen-fake", 20L, 10L, 20L), events.Where(e => e.Type == AgentEvent.Usage).Select(u => (u.MessageId, u.Model, u.InputTokens, u.CacheReadTokens, u.OutputTokens)).Single());
        Assert.False(events[^1].IsError);
    }

    [Fact]
    public void Responses_of_subagents_count_for_the_model_of_the_session()
    {
        var chats = Directory.CreateDirectory(Path.Combine(_root, "chats")).FullName;
        var subagents = Directory.CreateDirectory(Path.Combine(_root, "subagents", "s-1")).FullName;
        var transcript = Path.Combine(chats, "s-1.jsonl");
        File.WriteAllText(transcript, """{"uuid":"u-1","type":"assistant","model":"m","usageMetadata":{"promptTokenCount":3}}""" + "\n" + """{"uuid":"u-2","type":"user"}""" + "\n");
        File.WriteAllText(Path.Combine(subagents, "agent-a.jsonl"), """{"uuid":"u-3","type":"assistant","usageMetadata":{"promptTokenCount":4}}""" + "\n" + """{"uuid":"u-4","type":"assistant"}""" + "\n");
        var agent = Agent();

        Assert.Equal([("u-1", "m", 3L), ("u-3", "m", 4L)], agent.ReadUsage(transcript).Select(u => (u.MessageId!, u.Model!, u.InputTokens!.Value)));
        Assert.Empty(agent.ReadUsage(transcript));
    }

    private async Task<List<AgentEvent>> RunAsync(string mode, AgentRunRequest request)
    {
        _options.Environment["FAKE_HC_MODE"] = mode;
        var hcOptions = Options.Create(new HcOptions { Command = "dotnet", Arguments = [Path.Combine(AppContext.BaseDirectory, "Skipestro.FakeHc.dll"), Path.Combine(_root, "requests.log")] });
        await using var hc = new HcClient(hcOptions, NullLogger<HcClient>.Instance);
        using var components = new TestComponents();
        var runtime = new HcAgentRuntime(hc, hcOptions, [Agent()], components.Checker(), Options.Create(new WorkerOptions { Id = "w1" }), NullLogger<HcAgentRuntime>.Instance);

        var events = new List<AgentEvent>();
        await foreach (var agentEvent in runtime.RunAsync(request, Ct))
        {
            events.Add(agentEvent);
        }

        return events;
    }

    private QwenAgent Agent() =>
        new(Options.Create(new AgentsOptions { ByName = { [QwenAgent.AgentName] = _options } }), NullLogger<QwenAgent>.Instance);

    private Task<AgentCommand> PrepareAsync(AgentRunRequest request) =>
        Agent().PrepareAsync(request, Folders(), Ct);

    private TurnFolders Folders() => new(_root, Path.Combine(_root, "events"), Path.Combine(_root, "system-prompt"));
}
