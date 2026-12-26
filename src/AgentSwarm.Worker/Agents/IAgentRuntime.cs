using AgentSwarm.Contracts;

namespace AgentSwarm.Worker.Agents;

/// <summary>
/// Which agent should do what and where. <paramref name="Title"/> is the task's, for people to tell sessions apart.
/// </summary>
public sealed record AgentRunRequest(
    string Agent,
    string Prompt,
    string WorkingDirectory,
    string? ResumeSessionId = null,
    string? Model = null,
    string? Title = null);

/// <summary>
/// Something that happened in a session. <see cref="Type"/> is session_started, message, tool_use, usage,
/// result, error or cancelled; the other fields are set as the type needs. A usage event carries
/// the tokens of one model response, keyed by its <see cref="MessageId"/>.
/// </summary>
public sealed record AgentEvent(
    string Type,
    string? SessionId = null,
    string? Text = null,
    string? Name = null,
    bool? IsError = null,
    string? Subtype = null,
    string? Message = null,
    string? MessageId = null,
    string? Model = null,
    long? InputTokens = null,
    long? CacheCreationTokens = null,
    long? CacheReadTokens = null,
    long? OutputTokens = null)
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
    /// <summary>The agents set up on this worker, each with what keeps it from running, if anything does.</summary>
    IReadOnlyList<WorkerComponent> CheckAgents() => [];

    /// <summary>Ends sessions of this worker that outlived it, before any task runs.</summary>
    Task CloseLeftoversAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    IAsyncEnumerable<AgentEvent> RunAsync(AgentRunRequest request, CancellationToken cancellationToken);
}
