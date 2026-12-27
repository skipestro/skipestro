using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Worker.Agents.Hc;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Agents.Claude;

/// <summary>Claude Code.</summary>
internal sealed class ClaudeAgent(IOptions<AgentsOptions> agents, ILogger<ClaudeAgent> logger) : ITerminalAgent
{
    public const string AgentName = "claude";

    // Not in appsettings.json: configuration merges lists by position, so a shorter one in a node's settings would
    // keep the rest of these.
    private static readonly string[] DefaultTools = ["Read", "Write", "Edit", "Glob", "Grep", "Bash", "PowerShell"];

    private readonly ClaudeUsage _usage = new(logger);

    // Checked again and again.
    private bool _warned;

    public string Name => AgentName;

    public string QuestionTool => "AskUserQuestion";

    public WorkerComponent Check()
    {
        var options = agents.Value.ByName[Name];
        var signIn = ClaudeCredentials.Detect(options, Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!_warned && ClaudeCredentials.HasKeyAndToken(options, Environment.GetEnvironmentVariable))
        {
            _warned = true;
            logger.LogWarning(
                "Both {ApiKey} and {Token} are set; Claude Code signs in with the API key. Remove the one not meant.",
                ClaudeCredentials.ApiKeyVariable,
                ClaudeCredentials.TokenVariable);
        }

        var problem = AgentProgram.Missing(Command(options))
            ?? (signIn is null ? $"no credentials: set {ClaudeCredentials.ApiKeyVariable} or {ClaudeCredentials.TokenVariable}" : null);
        return WorkerComponent.Agent(Name, signIn, problem);
    }

    public async Task<AgentCommand> PrepareAsync(AgentRunRequest request, TurnFolders folders, CancellationToken cancellationToken)
    {
        var options = agents.Value.ByName[Name];
        var apiKey = options.Environment.GetValueOrDefault(ClaudeCredentials.ApiKeyVariable);
        await ClaudeFolder.PrepareAsync(options.Environment[ClaudeFolder.Variable], request.WorkingDirectory, apiKey, cancellationToken);

        var settingsFile = Path.Combine(folders.Files, "settings.json");
        await File.WriteAllTextAsync(settingsFile, Settings(folders.Events), cancellationToken);

        List<string> command =
        [
            Command(options),
            "--setting-sources", "project",
            "--settings", settingsFile,
            "--append-system-prompt-file", folders.SystemPromptFile,
            "--allowedTools", string.Join(',', options.AllowedTools.Count > 0 ? options.AllowedTools : [.. DefaultTools]),
        ];
        if ((options.PermissionMode ?? "acceptEdits") is { Length: > 0 } mode)
        {
            command.AddRange(["--permission-mode", mode]);
        }

        if ((request.Model ?? options.Model) is { Length: > 0 } model)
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

        if (folders.Prompt is not null)
        {
            command.AddRange(["--add-dir", folders.Prompt]);
        }

        command.AddRange(["--", request.Prompt]);
        return new AgentCommand(command, options.Environment);
    }

    public IReadOnlyList<AgentEvent> ReadUsage(string transcript) => _usage.Read(transcript);

    // Not a script: the one npm installs on Windows would take the prompt apart.
    private static string Command(AgentOptions options) => options.Command ?? "claude";

    private static string Settings(string events) => JsonSerializer.Serialize(new
    {
        hooks = HookEvents.For(events),

        // The repository's own MCP servers, which a session without a terminal loads without asking.
        enableAllProjectMcpServers = true,
    });
}
