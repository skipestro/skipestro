using AgentSwarm.Contracts;
using AgentSwarm.Tests.Shared;
using AgentSwarm.Worker.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Tests;

public sealed class SidecarAgentRuntimeTests : IDisposable
{
    private readonly string _workDir = Directory.CreateTempSubdirectory("agentswarm-sidecar-").FullName;

    [Fact]
    public async Task Events_are_read_until_the_result()
    {
        var events = await RunAsync("success", TestContext.Current.CancellationToken);

        Assert.Equal(
            [AgentEvent.SessionStarted, AgentEvent.AgentMessage, AgentEvent.ToolUse, AgentEvent.Usage, AgentEvent.Usage, AgentEvent.Result],
            events.Select(e => e.Type));
        var usage = events[3];
        Assert.NotNull(usage.MessageId);
        Assert.Equal("fake-model", usage.Model);
        Assert.Equal((1000L, 100L, 100L, 300L), (usage.InputTokens, usage.CacheCreationTokens, usage.CacheReadTokens, usage.OutputTokens));
        var result = events[^1];
        Assert.Equal("fake-session", result.SessionId);
        Assert.Equal(2, result.NumTurns);
        Assert.Equal("Fix the bug\n", await File.ReadAllTextAsync(Path.Combine(_workDir, "fake-agent.txt"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Model_of_the_request_wins_over_the_settings()
    {
        var options = FakeSidecar.Options();
        options.Model = "sonnet";
        var runtime = new SidecarAgentRuntime(Options.Create(options), NullLogger<SidecarAgentRuntime>.Instance);
        var texts = new List<string?>();

        await foreach (var agentEvent in runtime.RunAsync(new AgentRunRequest("Fix the bug", _workDir, Model: "haiku"), TestContext.Current.CancellationToken))
        {
            texts.Add(agentEvent.Text);
        }

        Assert.Contains("Working on it as haiku.", texts);
    }

    [Fact]
    public async Task Session_is_told_how_AgentSwarm_runs_it()
    {
        var rulesFile = Path.Combine(Directory.CreateTempSubdirectory("agentswarm-rules-").FullName, "rules.txt");
        var options = FakeSidecar.Options();
        options.Environment["FAKE_SIDECAR_RULES_FILE"] = rulesFile;
        var runtime = new SidecarAgentRuntime(Options.Create(options), NullLogger<SidecarAgentRuntime>.Instance);

        await foreach (var _ in runtime.RunAsync(new AgentRunRequest("Fix the bug", _workDir), TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(AgentRules.SystemPrompt, await File.ReadAllTextAsync(rulesFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Error_event_ends_the_run()
    {
        var events = await RunAsync("error", TestContext.Current.CancellationToken);

        Assert.Equal(AgentEvent.Error, events[^1].Type);
        Assert.Equal("fake failure", events[^1].Message);
    }

    [Fact]
    public async Task Result_carries_the_questions_the_agent_asked()
    {
        var events = await RunAsync("questions", TestContext.Current.CancellationToken);

        var questions = events[^1].Questions!;
        Assert.Equal(["format", "extras"], questions.Select(q => q.Id));
        var format = questions[0];
        Assert.False(format.MultiSelect);
        Assert.Equal("They are read on the forge.", format.Context);
        Assert.Equal(new QuestionOption("md", "Markdown", "Rendered by the forge.", Recommended: true), format.Options[0]);
        Assert.True(questions[1].MultiSelect);
        Assert.Equal(["usage", "history"], questions[1].Options.Where(o => o.Recommended).Select(o => o.Id));
    }

    [Fact]
    public async Task Exit_without_a_final_event_becomes_an_error()
    {
        var events = await RunAsync("crash", TestContext.Current.CancellationToken);

        Assert.Equal(AgentEvent.Error, events[^1].Type);
        Assert.Contains("exit", events[^1].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancelling_asks_the_sidecar_to_stop()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var events = new List<AgentEvent>();

        await foreach (var agentEvent in Runtime("hang").RunAsync(new AgentRunRequest("Fix the bug", _workDir), cancel.Token))
        {
            events.Add(agentEvent);
            if (agentEvent.Type == AgentEvent.SessionStarted)
            {
                await cancel.CancelAsync();
            }
        }

        Assert.Equal(AgentEvent.Cancelled, events[^1].Type);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_workDir, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp folder.
        }
    }

    private async Task<List<AgentEvent>> RunAsync(string mode, CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in Runtime(mode).RunAsync(new AgentRunRequest("Fix the bug", _workDir), cancellationToken))
        {
            events.Add(agentEvent);
        }

        return events;
    }

    private static SidecarAgentRuntime Runtime(string mode)
    {
        var options = FakeSidecar.Options();
        options.Environment["FAKE_SIDECAR_MODE"] = mode;
        return new SidecarAgentRuntime(Options.Create(options), NullLogger<SidecarAgentRuntime>.Instance);
    }
}
