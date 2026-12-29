using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Worker.Components;

namespace Skipestro.Worker.Agents.Hc;

/// <summary>
/// Runs an agent's session in a herdr terminal, where a person can watch it, answer it and take over. Every
/// turn gets a terminal of its own, closed when the turn ends: the next one resumes the session in a new one. What
/// happens comes from the session's hooks (<see cref="HookEvents"/>), not from the status herdr-core shows,
/// which an agent does not always report.
/// </summary>
internal sealed class HcAgentRuntime(
    HcClient hc,
    IOptions<HcOptions> options,
    IEnumerable<ITerminalAgent> agents,
    ComponentChecker components,
    IOptions<WorkerOptions> workerOptions,
    ILogger<HcAgentRuntime> logger) : IAgentRuntime
{
    internal const string WorkerLabel = "skipestro.worker";

    // Read by the panel in herdr/mods/projects, which names the tab after it.
    internal const string TaskLabel = "skipestro.task";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TerminalCheckInterval = TimeSpan.FromSeconds(2);

    // Given to the agent to write a turn's last response to the transcript, which may come after the turn's last hook.
    private static readonly TimeSpan TranscriptDelay = TimeSpan.FromMilliseconds(500);

    // Windows takes command lines of up to 32767 characters.
    private const int LongestPromptArgument = 20_000;

    // Of the one session that runs: its transcript as its hooks name it.
    private string? _transcript;

    public IReadOnlyList<WorkerComponent> CheckAgents() => agents.Select(a => a.Check()).ToList();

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

        var agent = agents.FirstOrDefault(a => a.Name == request.Agent)
            ?? throw new InvalidOperationException($"The agent '{request.Agent}' is not set up on this worker.");

        // The worker runs one session at a time, so any terminal of its own still open is a leftover.
        await CloseLeftoversAsync(cancellationToken);

        _transcript = null;
        var folder = Directory.CreateTempSubdirectory("skipestro-session-").FullName;
        var folders = new TurnFolders(folder, Path.Combine(folder, "events"), Path.Combine(folder, "system-prompt"));
        string? terminal = null;
        try
        {
            terminal = await StartAsync(agent, request, folders, cancellationToken);
            logger.LogInformation("Session of {Directory} runs in terminal {Terminal}.", request.WorkingDirectory, terminal);
            await foreach (var agentEvent in FollowAsync(agent, request, terminal, folders, cancellationToken))
            {
                if (agentEvent.IsFinal && _transcript is not null)
                {
                    await Task.Delay(TranscriptDelay, CancellationToken.None);
                    foreach (var usage in agent.ReadUsage(_transcript))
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

    private async Task<string> StartAsync(ITerminalAgent agent, AgentRunRequest request, TurnFolders folders, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folders.Events);
        Directory.CreateDirectory(folders.SystemPrompt);
        await File.WriteAllTextAsync(folders.InputFile, "", cancellationToken);

        // The component of an agent is what runs the session, or another it has no use for.
        var tools = components.ReadInstalled().Where(t => agents.All(a => a.Name != t.Name)).ToList();
        await File.WriteAllTextAsync(folders.SystemPromptFile, AgentRules.With(tools), cancellationToken);
        if (request.Prompt.Length > LongestPromptArgument)
        {
            folders = folders with { Prompt = Directory.CreateDirectory(Path.Combine(folders.Files, "prompt")).FullName };
            var promptFile = Path.Combine(folders.Prompt, "message.md");
            await File.WriteAllTextAsync(promptFile, request.Prompt, cancellationToken);
            request = request with { Prompt = $"This message was too long to pass directly. Read all of it from `{promptFile}` and act on it as if it stood here." };
        }

        var command = await agent.PrepareAsync(request, folders, cancellationToken);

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

        var environment = new Dictionary<string, string>(await components.GetEnvironmentAsync(cancellationToken));
        foreach (var (name, value) in options.Value.Environment.Concat(command.Environment))
        {
            environment[name] = value;
        }

        return await hc.RunAsync(command.Arguments, request.WorkingDirectory, environment, labels, cancellationToken);
    }

    /// <summary>Turns what the hooks report into events until the turn ends, or the terminal does.</summary>
    private async IAsyncEnumerable<AgentEvent> FollowAsync(
        ITerminalAgent agent,
        AgentRunRequest request,
        string terminal,
        TurnFolders folders,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var turn = new TurnEvents(agent.QuestionTool, request.WorkingDirectory);
        var started = TimeProvider.System.GetTimestamp();
        var checkedAt = started;
        var handed = new HashSet<string>(StringComparer.Ordinal);

        while (!cancellationToken.IsCancellationRequested)
        {
            // Looked at before the hooks' files: what a program that has ended left behind is then all there.
            string? ended = null;
            if (TimeProvider.System.GetElapsedTime(checkedAt) >= TerminalCheckInterval)
            {
                foreach (var usage in _transcript is null ? [] : agent.ReadUsage(_transcript))
                {
                    yield return usage;
                }

                ended = await EndOfAsync(terminal, cancellationToken);
                checkedAt = TimeProvider.System.GetTimestamp();
            }

            turn.Add(HookEvents.Collect(folders.Events));
            foreach (var agentEvent in turn.Take())
            {
                _transcript = turn.Transcript ?? _transcript;
                yield return agentEvent;
                if (agentEvent.IsFinal)
                {
                    yield break;
                }
            }

            _transcript = turn.Transcript ?? _transcript;
            if (agent.ReadsInput && request.Messages is not null && turn.SessionId is not null)
            {
                await HandOverAsync(request.Messages, handed, turn, folders.InputFile, cancellationToken);
            }

            if (ended is not null)
            {
                yield return new AgentEvent(AgentEvent.Error, turn.SessionId, Message: ended);
                yield break;
            }

            if (turn.SessionId is null && TimeProvider.System.GetElapsedTime(started) >= options.Value.StartTimeout)
            {
                yield return new AgentEvent(AgentEvent.Error, Message: await NotStartedAsync(terminal, cancellationToken));
                yield break;
            }

            await Task.Delay(PollInterval, CancellationToken.None);
        }

        yield return new AgentEvent(AgentEvent.Cancelled, turn.SessionId);
    }

    /// <summary>Gives the agent what a person has written since the last call. What it does not take up before its turn ends stays unread.</summary>
    private async Task HandOverAsync(
        Func<CancellationToken, Task<IReadOnlyList<PersonMessage>>> messages,
        HashSet<string> handed,
        TurnEvents turn,
        string inputFile,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (var message in await messages(cancellationToken))
            {
                if (handed.Contains(message.Id))
                {
                    continue;
                }

                // In one write, as the agent may read the file at any time.
                var line = JsonSerializer.SerializeToUtf8Bytes(new { type = "submit", text = message.Text });
                await using (var file = new FileStream(inputFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    await file.WriteAsync((byte[])[.. line, (byte)'\n'], CancellationToken.None);
                }

                handed.Add(message.Id);
                turn.Expect(message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The loop that called ends the turn.
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Could not hand a message to the agent; trying again.");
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
