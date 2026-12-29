using System.Text.Json;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Worker.Agents.Hc;

namespace Skipestro.Worker.Agents.Qwen;

/// <summary>Qwen Code with the model of an OpenAI-compatible server, such as one on this machine.</summary>
internal sealed class QwenAgent(IOptions<AgentsOptions> agents, ILogger<QwenAgent> logger) : ITerminalAgent
{
    public const string AgentName = "qwen";

    /// <summary>Qwen Code's own folder for the worker's sessions.</summary>
    public const string FolderVariable = "QWEN_HOME";

    private const string ServerVariable = "OPENAI_BASE_URL";
    private const string KeyVariable = "OPENAI_API_KEY";

    private static readonly string[] DefaultTools = ["read_file", "write_file", "edit", "glob", "grep_search", "list_directory", "run_shell_command"];

    // Ours, which Qwen Code takes on the command line only as text, then its own two and Claude Code's, which may be the
    // only one a repository has.
    private static readonly string[] InstructionFiles = [TurnFolders.SystemPromptName, "QWEN.md", "AGENTS.md", "CLAUDE.md"];

    private readonly QwenUsage _usage = new(logger);

    public string Name => AgentName;

    public string QuestionTool => "ask_user_question";

    public bool ReadsInput => true;

    public WorkerComponent Check()
    {
        var options = agents.Value.ByName[Name];
        var server = options.Environment.GetValueOrDefault(ServerVariable);
        var address = Uri.TryCreate(server, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri!.Authority : null;
        var problem = Program(options).Select(AgentProgram.Missing).FirstOrDefault(p => p is not null)
            ?? (address is null ? $"no model server: set {ServerVariable} to its address" : null)
            ?? (string.IsNullOrWhiteSpace(options.Model) ? "no model: set Model" : null);
        return WorkerComponent.Agent(Name, problem is null ? $"{options.Model} at {address}" : null, problem);
    }

    public async Task<AgentCommand> PrepareAsync(AgentRunRequest request, TurnFolders folders, CancellationToken cancellationToken)
    {
        var options = agents.Value.ByName[Name];
        Directory.CreateDirectory(options.Environment[FolderVariable]);

        // Read as the machine's settings, which win over those of the folder and of the repository.
        var settingsFile = Path.Combine(folders.Files, "settings.json");
        await File.WriteAllTextAsync(settingsFile, Settings(folders.Events), cancellationToken);

        // Values are joined to their options: a list would take the arguments after it, and a value may begin with a dash.
        List<string> command =
        [
            .. Program(options),
            "--auth-type=openai",
            $"--model={request.Model ?? options.Model}",
            $"--include-directories={folders.SystemPrompt}",
            $"--input-file={folders.InputFile}",
            $"--allowed-tools={string.Join(',', options.AllowedTools.Count > 0 ? options.AllowedTools : [.. DefaultTools])}",
            $"--approval-mode={options.PermissionMode ?? "auto-edit"}",
        ];
        if (request.ResumeSessionId is not null)
        {
            command.Add($"--resume={request.ResumeSessionId}");
        }

        if (folders.Prompt is not null)
        {
            command.Add($"--include-directories={folders.Prompt}");
        }

        command.Add($"--prompt-interactive={request.Prompt}");

        var environment = new Dictionary<string, string>(options.Environment) { ["QWEN_CODE_SYSTEM_SETTINGS_PATH"] = settingsFile };

        // Qwen Code wants a key even for a server that asks for none.
        environment.TryAdd(KeyVariable, "none");
        UseGitBash(environment);
        return new AgentCommand(command, environment);
    }

    public IReadOnlyList<AgentEvent> ReadUsage(string transcript) => _usage.Read(transcript);

    /// <summary>
    /// The program, or node with it if it is a script: npm installs no executable on Windows but a batch file, which
    /// would take the prompt apart.
    /// </summary>
    private static string[] Program(AgentOptions options) =>
        options.Command is { } command && command.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? ["node", command] : [options.Command ?? "qwen"];

    /// <summary>
    /// Has the session's commands run in Git Bash on Windows, as Claude Code does. Qwen Code uses it when it seems to be started
    /// from it, and takes the first bash on the PATH, which may be the one of WSL.
    /// </summary>
    private static void UseGitBash(Dictionary<string, string> environment)
    {
        if (OperatingSystem.IsWindows() && AgentProgram.Find("git") is { } git)
        {
            // In cmd, bin or mingw64\bin of Git's folder.
            for (var folder = Path.GetDirectoryName(git); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(Path.Combine(folder, "bin", "bash.exe")))
                {
                    environment["MSYSTEM"] = "MINGW64";
                    environment["PATH"] = Path.Combine(folder, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
                    return;
                }
            }
        }
    }

    private static string Settings(string events) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["hooks"] = HookEvents.WithArguments(events),
        ["context"] = new { fileName = InstructionFiles, loadFromIncludeDirectories = true },

        // In the background a subagent would outlive the turn, whose end closes the terminal.
        ["agents"] = new { defaultBackground = false },
        ["general"] = new { enableAutoUpdate = false },
        ["privacy"] = new { usageStatisticsEnabled = false },

        // Requests beside the task's own, which a local model would serve instead of it.
        ["ui"] = new { enableFollowupSuggestions = false },
        ["memory"] = new { enableManagedAutoMemory = false, enableManagedAutoDream = false, enableAutoSkill = false },
    });
}
