namespace AgentSwarm.Contracts;

/// <summary>
/// Sent by a worker on start-up and each time its NATS connection is restored, as a core NATS request, with the
/// version of its build and every task it holds a row for, which the master compares with its own records.
/// </summary>
public sealed record RegisterRequest(
    string WorkerId,
    int ProtocolVersion,
    IReadOnlyList<string> Repositories,
    AgentAuth AgentAuth,
    string? Version = null,
    IReadOnlyList<HeldAssignment>? Tasks = null);

/// <summary>A task a worker holds, with the number of the assignment it holds it under.</summary>
public sealed record HeldAssignment(string TaskId, int Assignment);

/// <summary>How a worker's agent signs in to Claude, as far as the worker can tell from its settings.</summary>
public enum AgentAuth
{
    /// <summary>No credentials found: the worker cannot run a session, so it is given no tasks.</summary>
    None,

    /// <summary>An API key, <c>ANTHROPIC_API_KEY</c>.</summary>
    ApiKey,

    /// <summary>A subscription's long-lived token from <c>claude setup-token</c>, <c>CLAUDE_CODE_OAUTH_TOKEN</c>.</summary>
    SubscriptionToken,

    /// <summary>A subscription signed in by <c>claude</c> itself, kept in its credentials file.</summary>
    SubscriptionLogin,
}

/// <summary>
/// Published by a registered worker every few seconds, as a core NATS message on its own heartbeat subject, which
/// names it; the master shows it online while they come.
/// </summary>
public sealed record Heartbeat(DateTimeOffset SentAt);

/// <summary>The master's reply to <see cref="RegisterRequest"/>.</summary>
public sealed record RegisterReply(bool Accepted, string? Reason = null);

/// <summary>
/// A repository a task works on. <paramref name="Path"/> is its folder inside the task's working copy;
/// empty for the root, which is where the agent runs. <paramref name="Author"/> signs the agent's commits
/// in it: the forge user the master acts as, or <see cref="CommitAuthor.Default"/> when null. <paramref name="Branch"/>
/// is the task branch's name, which the master settles once for every run of the task; while it has none, the
/// worker names the branch after the task's id and the agent proposes a name, told <paramref name="BranchReason"/>,
/// why the master's template gave none.
/// </summary>
public sealed record TaskRepository(
    string Name,
    string RemoteUrl,
    string BaseBranch,
    string Path = "",
    CommitAuthor? Author = null,
    string? Branch = null,
    string? BranchReason = null);

/// <summary>Who the agent's commits are by. The worker adds its own id to the name.</summary>
public sealed record CommitAuthor(string Name, string Email)
{
    /// <summary>The author of commits in a repository that is not on a forge.</summary>
    public static CommitAuthor Default { get; } = new("AgentSwarm", "agentswarm@localhost");
}

/// <summary>
/// Master to worker: run a task, on <paramref name="Model"/> if the master chose one (an alias such as
/// <c>haiku</c> or a full model id), else on the model the worker's sidecar settings name.
/// <paramref name="Assignment"/> grows each time the master assigns the task again; the worker puts it on every
/// event of the task, and the master ignores events of an older one.
/// </summary>
public sealed record AssignTask(
    string TaskId,
    IReadOnlyList<TaskRepository> Repositories,
    string Title,
    string Description,
    string? ResumeSessionId = null,
    string? Model = null,
    int Assignment = 0);

/// <summary>
/// Master to worker: resume the finished session of a task with one more message, e.g. the
/// comments of a review that asked for changes. <paramref name="Branches"/> names, by repository, task branches
/// that had no name, as a person chose them.
/// </summary>
public sealed record ContinueTask(string TaskId, string Message, IReadOnlyDictionary<string, string>? Branches = null);

/// <summary>
/// Master to worker: the task has ended for good; drop its working copy, stopping a run that has begun first. With
/// an <paramref name="Assignment"/>, only a copy the worker holds under that number.
/// </summary>
public sealed record ReleaseTask(string TaskId, int? Assignment = null);

/// <summary>
/// Master to worker: stop a task and release its slot. With an <paramref name="Assignment"/>, only a copy the worker
/// holds under that number.
/// </summary>
public sealed record CancelTask(string TaskId, int? Assignment = null);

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
    string? SessionId = null,
    int Assignment = 0);

/// <summary>How a task run ended.</summary>
public enum TaskOutcome
{
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>
    /// The agent asked a person questions and ended its turn: the worker pushed nothing and keeps the working
    /// copy and the session, which a <see cref="ContinueTask"/> with the answers resumes.
    /// </summary>
    AwaitingAnswers,
}

/// <summary>
/// A choice the agent left to a person: <paramref name="Id"/> is unique among the questions of one ask.
/// With <paramref name="MultiSelect"/> any number of options may be chosen, else exactly one;
/// <paramref name="Context"/> says why it matters. A <see cref="QuestionKind.BranchName"/> question offers names for
/// the task branch in <paramref name="Repository"/>.
/// </summary>
public sealed record AgentQuestion(
    string Id,
    string Question,
    IReadOnlyList<QuestionOption> Options,
    bool MultiSelect = false,
    string? Context = null,
    QuestionKind Kind = QuestionKind.Choice,
    string? Repository = null);

/// <summary>What a person's answer to an <see cref="AgentQuestion"/> decides.</summary>
public enum QuestionKind
{
    /// <summary>A choice the agent carries on with.</summary>
    Choice,

    /// <summary>
    /// The name of a task branch that had none: the chosen option's label, or the person's own name in the note
    /// of their answer.
    /// </summary>
    BranchName,
}

/// <summary>An answer the agent offers to a question; the recommended ones are chosen until a person says otherwise.</summary>
public sealed record QuestionOption(string Id, string Label, string? Description = null, bool Recommended = false);

/// <summary>A task branch the worker pushed: the repository, the branch and its head.</summary>
public sealed record RepositoryChange(string Repository, string Branch, string CommitSha);

/// <summary>
/// Worker to master: a task run ended. <paramref name="Changes"/> lists the repositories whose task
/// branch moved past its base and was pushed; <paramref name="Questions"/> what the agent asked, with
/// <see cref="TaskOutcome.AwaitingAnswers"/>.
/// </summary>
public sealed record TaskResult(
    string TaskId,
    TaskOutcome Outcome,
    IReadOnlyList<RepositoryChange>? Changes = null,
    string? SessionId = null,
    int? Turns = null,
    string? Error = null,
    IReadOnlyList<AgentQuestion>? Questions = null,
    int Assignment = 0);

/// <summary>
/// Worker to master: the tokens of one model response in a task's session, by kind. The messages
/// of one response share <paramref name="MessageId"/>, and a later report of it supersedes an
/// earlier one.
/// </summary>
public sealed record TaskUsage(
    string TaskId,
    string MessageId,
    string? Model,
    long InputTokens,
    long CacheCreationTokens,
    long CacheReadTokens,
    long OutputTokens,
    int Assignment = 0);
