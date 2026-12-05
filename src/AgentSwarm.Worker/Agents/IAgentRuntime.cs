namespace AgentSwarm.Worker.Agents;

/// <summary>What the agent should do and where.</summary>
public sealed record AgentRunRequest(string Prompt, string WorkingDirectory, string? ResumeSessionId = null, string? Model = null);

/// <summary>
/// One line from the sidecar. <see cref="Type"/> is session_started, message, tool_use,
/// result, error or cancelled; the other fields are set as the type needs.
/// </summary>
public sealed record AgentEvent(
    string Type,
    string? SessionId = null,
    string? Text = null,
    string? Name = null,
    bool? IsError = null,
    string? Subtype = null,
    int? NumTurns = null,
    decimal? CostUsd = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    string? Message = null)
{
    public const string SessionStarted = "session_started";
    public const string AgentMessage = "message";
    public const string ToolUse = "tool_use";
    public const string Result = "result";
    public const string Error = "error";
    public const string Cancelled = "cancelled";

    public bool IsFinal => Type is Result or Error or Cancelled;
}

/// <summary>Runs one agent session and streams its events; the last event is final.</summary>
public interface IAgentRuntime
{
    IAsyncEnumerable<AgentEvent> RunAsync(AgentRunRequest request, CancellationToken cancellationToken);
}
