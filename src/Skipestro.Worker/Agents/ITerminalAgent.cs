using Skipestro.Contracts;

namespace Skipestro.Worker.Agents;

/// <summary>How to start a session: the program with its arguments, and the variables it needs.</summary>
internal sealed record AgentCommand(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// The folders of one turn: <paramref name="Files"/> for what the agent has to be given as a file, <paramref name="Events"/>
/// for what its hooks report, <paramref name="SystemPrompt"/> with nothing but the file of that name, what the agent is to have
/// on top of its own system prompt, and <paramref name="Prompt"/>, set if the prompt sends the agent there to read the rest of it.
/// </summary>
internal sealed record TurnFolders(string Files, string Events, string SystemPrompt, string? Prompt = null)
{
    public const string SystemPromptName = "skipestro-system-prompt.md";

    public string SystemPromptFile => Path.Combine(SystemPrompt, SystemPromptName);

    /// <summary>Where an agent that <see cref="ITerminalAgent.ReadsInput"/> looks for messages.</summary>
    public string InputFile => Path.Combine(Files, "input.jsonl");
}

/// <summary>
/// An agent that runs in a terminal and reports through hooks named and filled as Claude Code's are. What is the same
/// for every agent, the terminal and the course of a turn, is in <see cref="Hc.HcAgentRuntime"/>.
/// </summary>
internal interface ITerminalAgent
{
    /// <summary>The name tasks and settings know the agent by.</summary>
    string Name { get; }

    /// <summary>The tool by which the agent asks the person at the terminal.</summary>
    string QuestionTool { get; }

    /// <summary>Whether the agent takes messages up in the midst of a turn, from lines added to <see cref="TurnFolders.InputFile"/>.</summary>
    bool ReadsInput => false;

    /// <summary>Whether a session could start: the program is there and there is a way to sign in.</summary>
    WorkerComponent Check();

    /// <summary>Writes what the session needs to find and says how to start it.</summary>
    Task<AgentCommand> PrepareAsync(AgentRunRequest request, TurnFolders folders, CancellationToken cancellationToken);

    /// <summary>The usage of the model responses a session's transcript gained since the last call.</summary>
    IReadOnlyList<AgentEvent> ReadUsage(string transcript);
}
