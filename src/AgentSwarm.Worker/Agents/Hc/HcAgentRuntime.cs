using AgentSwarm.Contracts;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Agents.Hc;

/// <summary>
/// Runs a session as Claude Code in a herdr terminal, where a person can watch it, answer it and take over. Every
/// turn gets a terminal of its own, closed when the turn ends: the next one resumes the session in a new one. What
/// happens comes from the session's hooks (<see cref="HookEvents"/>), not from the status herdr-core shows,
/// which Claude Code does not always report.
/// </summary>
internal sealed class HcAgentRuntime(
    HcClient hc,
    IOptions<HcOptions> options,
    IOptions<AgentOptions> agentOptions,
    IOptions<WorkerOptions> workerOptions,
    ILogger<HcAgentRuntime> logger) : IAgentRuntime
{
    internal const string WorkerLabel = "agentswarm.worker";

    // Read by the panel in herdr/mods/projects, which names the tab after it.
    internal const string TaskLabel = "agentswarm.task";

    private const string QuestionTool = "AskUserQuestion";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TerminalCheckInterval = TimeSpan.FromSeconds(2);

    // Given to Claude Code to write a turn's last response to the transcript, which may come after the turn's last hook.
    private static readonly TimeSpan TranscriptDelay = TimeSpan.FromMilliseconds(500);

    // Windows takes command lines of up to 32767 characters.
    private const int LongestPromptArgument = 20_000;

    private readonly SessionUsage _usage = new(logger);

    // Of the one session that runs, as its hooks name it.
    private string? _transcript;

    public bool ProposesBranchNames => false;

    public async Task CloseLeftoversAsync(CancellationToken cancellationToken)
    {
        foreach (var terminal in await hc.ListAsync(WorkerLabel, workerOptions.Value.Id, cancellationToken))
        {
            logger.LogWarning("Closing terminal {Terminal}, left by an earlier run.", terminal.Address);
            await hc.CloseAsync(terminal.Address, cancellationToken);
        }
    }

    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The worker runs one session at a time, so any terminal of its own still open is a leftover.
        await CloseLeftoversAsync(cancellationToken);

        _transcript = null;
        var folder = Directory.CreateTempSubdirectory("agentswarm-session-").FullName;
        string? terminal = null;
        try
        {
            terminal = await StartAsync(request, folder, cancellationToken);
            logger.LogInformation("Session of {Directory} runs in terminal {Terminal}.", request.WorkingDirectory, terminal);
            await foreach (var agentEvent in FollowAsync(terminal, folder, cancellationToken))
            {
                if (agentEvent.IsFinal && _transcript is not null)
                {
                    await Task.Delay(TranscriptDelay, CancellationToken.None);
                    foreach (var usage in _usage.Read(_transcript))
                    {
                        yield return usage;
                    }
                }

                yield return agentEvent;
            }
        }
        finally
        {
            await CleanUpAsync(terminal, folder);
        }
    }

    private async Task<string> StartAsync(AgentRunRequest request, string folder, CancellationToken cancellationToken)
    {
        var agent = agentOptions.Value;
        var apiKey = agent.Environment.GetValueOrDefault(AgentCredentials.ApiKeyVariable);
        await ClaudeFolder.PrepareAsync(agent.Environment[ClaudeFolder.Variable], request.WorkingDirectory, apiKey, cancellationToken);

        var settingsFile = Path.Combine(folder, "settings.json");
        var events = Directory.CreateDirectory(Path.Combine(folder, "events")).FullName;
        await File.WriteAllTextAsync(settingsFile, HookEvents.Settings(events), cancellationToken);

        var prompt = request.Prompt;
        List<string> command = [options.Value.Claude, "--setting-sources", "project", "--settings", settingsFile, "--append-system-prompt", AgentRules.InTerminal];
        if (agent.AllowedTools.Count > 0)
        {
            command.AddRange(["--allowedTools", string.Join(',', agent.AllowedTools)]);
        }

        if (!string.IsNullOrWhiteSpace(agent.PermissionMode))
        {
            command.AddRange(["--permission-mode", agent.PermissionMode]);
        }

        if ((request.Model ?? agent.Model) is { Length: > 0 } model)
        {
            command.AddRange(["--model", model]);
        }

        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            command.AddRange(["--name", request.Title]);
        }

        if (request.ResumeSessionId is not null)
        {
            command.AddRange(["--resume", request.ResumeSessionId]);
        }

        if (prompt.Length > LongestPromptArgument)
        {
            var promptFolder = Directory.CreateDirectory(Path.Combine(folder, "prompt")).FullName;
            var promptFile = Path.Combine(promptFolder, "message.md");
            await File.WriteAllTextAsync(promptFile, prompt, cancellationToken);
            command.AddRange(["--add-dir", promptFolder]);
            prompt = $"This message was too long to pass directly. Read all of it from `{promptFile}` and act on it as if it stood here.";
        }

        command.AddRange(["--", prompt]);

        // herdr shows a terminal in the space and tab its labels name, and makes those it does not have yet.
        var labels = new Dictionary<string, string>
        {
            [WorkerLabel] = workerOptions.Value.Id,
            ["herdr.space"] = options.Value.Space,
            ["herdr.tab"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(request.WorkingDirectory)),
        };
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            labels[TaskLabel] = request.Title;
        }

        return await hc.RunAsync(command, request.WorkingDirectory, agent.Environment, labels, cancellationToken);
    }

    /// <summary>Turns what the hooks report into events until the turn ends, or the terminal does.</summary>
    private async IAsyncEnumerable<AgentEvent> FollowAsync(string terminal, string folder, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var events = Path.Combine(folder, "events");
        var started = TimeProvider.System.GetTimestamp();
        var checkedAt = started;
        string? sessionId = null;
        string? lastTool = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            // Looked at before the hooks' files: what a program that has ended left behind is then all there.
            string? ended = null;
            if (TimeProvider.System.GetElapsedTime(checkedAt) >= TerminalCheckInterval)
            {
                foreach (var usage in _transcript is null ? [] : _usage.Read(_transcript))
                {
                    yield return usage;
                }

                ended = await EndOfAsync(terminal, cancellationToken);
                checkedAt = TimeProvider.System.GetTimestamp();
            }

            foreach (var input in HookEvents.Collect(events))
            {
                _transcript = (string?)input["transcript_path"] ?? _transcript;
                foreach (var agentEvent in Translate(input, sessionId, lastTool))
                {
                    sessionId = agentEvent.SessionId ?? sessionId;
                    lastTool = agentEvent.Name ?? lastTool;
                    yield return agentEvent;
                    if (agentEvent.IsFinal)
                    {
                        yield break;
                    }
                }
            }

            if (ended is not null)
            {
                yield return new AgentEvent(AgentEvent.Error, sessionId, Message: ended);
                yield break;
            }

            if (sessionId is null && TimeProvider.System.GetElapsedTime(started) >= options.Value.StartTimeout)
            {
                yield return new AgentEvent(AgentEvent.Error, Message: await NotStartedAsync(terminal, cancellationToken));
                yield break;
            }

            await Task.Delay(PollInterval, CancellationToken.None);
        }

        yield return new AgentEvent(AgentEvent.Cancelled, sessionId);
    }

    /// <summary>The events of one hook's input, given the session and the last tool known so far.</summary>
    private static IEnumerable<AgentEvent> Translate(JsonNode input, string? sessionId, string? lastTool)
    {
        var session = (string?)input["session_id"];
        var text = (string?)input["last_assistant_message"];
        switch ((string?)input["hook_event_name"])
        {
            // Also sent when the session's context is compacted.
            case "SessionStart" when session != sessionId:
                yield return new AgentEvent(AgentEvent.SessionStarted, session);
                break;

            case "PreToolUse":
                var tool = (string?)input["tool_name"];
                yield return new AgentEvent(AgentEvent.ToolUse, Name: tool);
                if (tool == QuestionTool)
                {
                    yield return new AgentEvent(AgentEvent.AgentMessage, Text: TerminalWait.Question);
                }

                break;

            // A question is followed by one too, though it needs no permission.
            case "Notification" when (string?)input["notification_type"] == "permission_prompt" && lastTool != QuestionTool:
                yield return new AgentEvent(AgentEvent.AgentMessage, Text: TerminalWait.Permission + (string?)input["message"]);
                break;

            case "Stop":
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return new AgentEvent(AgentEvent.AgentMessage, Text: text);
                }

                yield return new AgentEvent(AgentEvent.Result, session, text, IsError: false, Subtype: "success");
                break;

            case "StopFailure":
                yield return new AgentEvent(AgentEvent.Result, session, text, IsError: true, Subtype: (string?)input["error"]);
                break;
        }
    }

    /// <summary>Why the terminal runs no session any more; null while it does.</summary>
    private async Task<string?> EndOfAsync(string terminal, CancellationToken cancellationToken)
    {
        try
        {
            var state = await hc.GetAsync(terminal, cancellationToken);
            return state.Live ? null : $"The agent's terminal ended before its turn did ({state.Reason ?? "no reason given"}, exit code {state.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).";
        }
        catch (HcException ex) when (ex.Kind == HcException.NotFound)
        {
            return "The agent's terminal was closed before its turn ended.";
        }
        catch (HcException ex)
        {
            // The core restarts for its updates while its terminals run on.
            logger.LogWarning(ex, "Could not look at terminal {Terminal}; trying again.", terminal);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string> NotStartedAsync(string terminal, CancellationToken cancellationToken)
    {
        var message = $"No session started within {options.Value.StartTimeout}.";
        try
        {
            var screen = await hc.ReadScreenAsync(terminal, cancellationToken);
            var lines = screen.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return $"{message} The terminal shows:\n{string.Join('\n', lines)}";
        }
        catch (Exception ex) when (ex is HcException or OperationCanceledException)
        {
            return message;
        }
    }

    private async Task CleanUpAsync(string? terminal, string folder)
    {
        if (terminal is not null)
        {
            try
            {
                await hc.CloseAsync(terminal, CancellationToken.None);
            }
            catch (HcException ex)
            {
                logger.LogWarning(ex, "Could not close terminal {Terminal}; the next run closes it.", terminal);
            }
        }

        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove {Folder}.", folder);
        }
    }
}
