namespace AgentSwarm.Contracts;

/// <summary>Sent by a worker on start-up, as a core NATS request.</summary>
public sealed record RegisterRequest(
    string WorkerId,
    int ProtocolVersion,
    int Slots,
    IReadOnlyList<string> Repositories);

/// <summary>The master's reply to <see cref="RegisterRequest"/>.</summary>
public sealed record RegisterReply(bool Accepted, string? Reason = null);

/// <summary>Master to worker: run a task.</summary>
public sealed record AssignTask(
    string TaskId,
    string Repository,
    string Title,
    string Description,
    string? ResumeSessionId = null);

/// <summary>Master to worker: stop a task and release its slot.</summary>
public sealed record CancelTask(string TaskId);

/// <summary>Kind of a <see cref="TaskProgress"/> report.</summary>
public enum ProgressKind
{
    /// <summary>The worker took the task and is preparing the workspace.</summary>
    Started,

    /// <summary>The agent session started; carries the session id.</summary>
    SessionStarted,

    /// <summary>Text the agent wrote.</summary>
    AgentMessage,

    /// <summary>The agent called a tool.</summary>
    ToolUse,
}

/// <summary>Worker to master: something happened while a task runs.</summary>
public sealed record TaskProgress(
    string TaskId,
    ProgressKind Kind,
    string? Summary = null,
    string? SessionId = null);

/// <summary>How a task run ended.</summary>
public enum TaskOutcome
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>Worker to master: a task run ended.</summary>
public sealed record TaskResult(
    string TaskId,
    TaskOutcome Outcome,
    string? Branch = null,
    string? CommitSha = null,
    string? SessionId = null,
    int? Turns = null,
    decimal? CostUsd = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    string? Error = null);
