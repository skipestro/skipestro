namespace Skipestro.Contracts;

/// <summary>
/// Sent by a worker on start-up and each time its NATS connection is restored, as a core NATS request, with the
/// version of its build and every task it holds a row for, which the master compares with its own records.
/// The icons are those its components name, by their hash. It takes tasks on each of the repositories alone and on each of the
/// workspaces, by their names in the master's catalog.
/// </summary>
public sealed record RegisterRequest(
    string WorkerId,
    int ProtocolVersion,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<WorkerComponent> Components,
    string? Version = null,
    IReadOnlyList<HeldAssignment>? Tasks = null,
    IReadOnlyDictionary<string, string>? Icons = null,
    IReadOnlyList<string>? Workspaces = null);

/// <summary>A task a worker holds, with the number of the assignment it holds it under.</summary>
public sealed record HeldAssignment(string TaskId, int Assignment);

/// <summary>
/// Published by a registered worker every few seconds, as a core NATS message on its own heartbeat subject, which
/// names it; the master shows it online while they come.
/// </summary>
public sealed record Heartbeat(DateTimeOffset SentAt);

/// <summary>The master's reply to <see cref="RegisterRequest"/>.</summary>
public sealed record RegisterReply(bool Accepted, string? Reason = null);

/// <summary>
/// Worker to master, as a core NATS request: git is about to clone, fetch or push the repository, by its name in the catalog, for a task the worker has.
/// </summary>
public sealed record GitSignInRequest(string TaskId, string Repository);

/// <summary>
/// The master's reply to <see cref="GitSignInRequest"/>, sent to the worker's own inbox only and kept nowhere. Without anything in it git signs in with
/// what the worker has itself. A <paramref name="Refusal"/> is final, with <paramref name="Unavailable"/> the worker asks again later.
/// </summary>
/// <param name="Site">Start of the addresses it is good for, such as <c>https://github.com</c>.</param>
/// <param name="UserName">The user name.</param>
/// <param name="Password">The password: a token that ends soon.</param>
/// <param name="Refusal">Why the worker gets none.</param>
/// <param name="Unavailable">Why there is none now.</param>
public sealed record GitSignInReply(string? Site = null, string? UserName = null, string? Password = null, string? Refusal = null, string? Unavailable = null)
{
    /// <summary>Without the password, so that it gets into no log.</summary>
    public override string ToString() => $"{nameof(GitSignInReply)} {{ {Site} {UserName} {Refusal} {Unavailable} }}";
}

/// <summary>
/// A repository a task works on. <paramref name="Path"/> is its folder inside the task's working copy;
/// empty for the root, which is where the agent runs. <paramref name="Author"/> signs the agent's commits
/// in it: whom the master's catalog names for its forge, or <see cref="CommitAuthor.Default"/> when null. <paramref name="Branch"/>
/// is the task branch's name, which the master settles once for every run of the task.
/// </summary>
public sealed record TaskRepository(
    string Name,
    string RemoteUrl,
    string BaseBranch,
    string Branch,
    string Path = "",
    CommitAuthor? Author = null);

/// <summary>Who the agent's commits are by. The worker adds its own id to the name.</summary>
public sealed record CommitAuthor(string Name, string Email)
{
    /// <summary>The author of commits in a repository that is on no forge, or on one that names nobody.</summary>
    public static CommitAuthor Default { get; } = new("Skipestro", "skipestro@localhost");
}

/// <summary>
/// Master to worker: run a task, on <paramref name="Model"/> if the master chose one (an alias such as
/// <c>haiku</c> or a full model id), else on the model the worker's settings name.
/// <paramref name="Agent"/> is the name of the agent to run it, the one that later runs of the task on this worker resume;
/// an assignment from before agents had names means Claude Code.
/// <paramref name="Assignment"/> grows each time the master assigns the task again; the worker puts it on every
/// event of the task, and the master ignores events of an older one.
/// <paramref name="Workspace"/> is the workspace whose repositories these are; null for a task on one repository alone.
/// </summary>
public sealed record AssignTask(
    string TaskId,
    IReadOnlyList<TaskRepository> Repositories,
    string Title,
    string Description,
    string? ResumeSessionId = null,
    string? Model = null,
    int Assignment = 0,
    string Agent = "claude",
    string? Workspace = null);

/// <summary>
/// Master to worker: resume the finished session of a task with one more message, e.g. the
/// comments of a review that asked for changes.
/// </summary>
public sealed record ContinueTask(string TaskId, string Message);

/// <summary>
/// Master to worker: a person's message for the agent of a task that the worker runs or is about to run. A worker that has ended the
/// run drops it: the master, not told that it was read, gives it again with the next run.
/// </summary>
public sealed record TellAgent(string TaskId, string MessageId, string Text, int Assignment);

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

/// <summary>
/// Worker to master: something happened while a task runs. The <paramref name="Summary"/> of an agent's message is the whole of it, but
/// for one longer than <see cref="TaskResult.MaxReportLength"/>, and <paramref name="MessageId"/> that of its <see cref="MessageDraft"/>s, if there were any.
/// The <paramref name="Detail"/> of a tool call says what it is on, such as a file or a command.
/// </summary>
public sealed record TaskProgress(
    string TaskId,
    ProgressKind Kind,
    string? Summary = null,
    string? SessionId = null,
    int Assignment = 0,
    string? MessageId = null,
    string? Detail = null);

/// <summary>Worker to master: the agent has taken up a message that came with <see cref="TellAgent"/>.</summary>
public sealed record MessageRead(string TaskId, string MessageId, int Assignment = 0);

/// <summary>
/// Published by a worker as a core NATS message while its agent writes: all there is of the message so far. It is kept nowhere, and one that
/// is lost does no harm, since the next has it too and the whole message comes as <see cref="TaskProgress"/>.
/// </summary>
public sealed record MessageDraft(string TaskId, string MessageId, string Text, int Assignment = 0);

/// <summary>How a task run ended.</summary>
public enum TaskOutcome
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A task branch the worker pushed: the repository, the branch and its head.</summary>
public sealed record RepositoryChange(string Repository, string Branch, string CommitSha);

/// <summary>
/// Worker to master: a task run ended. <paramref name="Changes"/> lists the repositories whose task
/// branch moved past its base and was pushed. <paramref name="Report"/> is what the agent said last, whole but
/// for one longer than <see cref="MaxReportLength"/>; a worker from before reports leaves it out.
/// </summary>
public sealed record TaskResult(
    string TaskId,
    TaskOutcome Outcome,
    IReadOnlyList<RepositoryChange>? Changes = null,
    string? SessionId = null,
    string? Error = null,
    int Assignment = 0,
    string? Report = null)
{
    /// <summary>The most characters of a report sent, which keeps the message below NATS' limit however they are escaped.</summary>
    public const int MaxReportLength = 100_000;
}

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
