using AgentSwarm.Contracts;

namespace AgentSwarm.Worker.Agents;

/// <summary>
/// What the agent should do and where; <paramref name="UnnamedBranches"/> maps each repository whose task branch has
/// no name to why, and the agent proposes names for them. <paramref name="Title"/> is the task's, for people to tell sessions apart.
/// </summary>
public sealed record AgentRunRequest(
    string Prompt,
    string WorkingDirectory,
    string? ResumeSessionId = null,
    string? Model = null,
    IReadOnlyDictionary<string, string>? UnnamedBranches = null,
    string? Title = null);

/// <summary>
/// One line from the sidecar. <see cref="Type"/> is session_started, message, tool_use, usage,
/// result, error or cancelled; the other fields are set as the type needs. A usage event carries
/// the tokens of one model response, keyed by its <see cref="MessageId"/>; a result, the questions the agent
/// asked a person.
/// </summary>
public sealed record AgentEvent(
    string Type,
    string? SessionId = null,
    string? Text = null,
    string? Name = null,
    bool? IsError = null,
    string? Subtype = null,
    int? NumTurns = null,
    string? Message = null,
    string? MessageId = null,
    string? Model = null,
    long? InputTokens = null,
    long? CacheCreationTokens = null,
    long? CacheReadTokens = null,
    long? OutputTokens = null,
    IReadOnlyList<AgentQuestion>? Questions = null)
{
    public const string SessionStarted = "session_started";
    public const string AgentMessage = "message";
    public const string ToolUse = "tool_use";
    public const string Usage = "usage";
    public const string Result = "result";
    public const string Error = "error";
    public const string Cancelled = "cancelled";

    public bool IsFinal => Type is Result or Error or Cancelled;
}

/// <summary>Runs one agent session and streams its events; the last event is final.</summary>
public interface IAgentRuntime
{
    /// <summary>Whether its sessions can propose names for task branches that have none.</summary>
    bool ProposesBranchNames => true;

    /// <summary>Ends sessions of this worker that outlived it, before any task runs.</summary>
    Task CloseLeftoversAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    IAsyncEnumerable<AgentEvent> RunAsync(AgentRunRequest request, CancellationToken cancellationToken);
}
