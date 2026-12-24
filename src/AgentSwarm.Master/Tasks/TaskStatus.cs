namespace AgentSwarm.Master.Tasks;

/// <summary>States of a task on the master.</summary>
public static class SwarmTaskStatus
{
    /// <summary>Not ready for an agent yet; a person or an orchestrating agent queues it once it says what to do.</summary>
    public const string Draft = "Draft";
    public const string Queued = "Queued";
    public const string Assigned = "Assigned";
    public const string Running = "Running";

    /// <summary>The agent finished; its pull requests wait for a human.</summary>
    public const string InReview = "InReview";

    /// <summary>The task was accepted, or every pull request of it is merged.</summary>
    public const string Done = "Done";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";

    /// <summary>
    /// A person stopped the task. Its working copy and session wait on its worker, leaving it free for other tasks, until
    /// a person continues it, queues it again or cancels it.
    /// </summary>
    public const string Stopped = "Stopped";

    /// <summary>
    /// The agent asked a person questions and ended its turn. Its working copy and session wait on its worker, leaving it
    /// free for other tasks, for as long as the answers take; they continue the same session.
    /// </summary>
    public const string AwaitingAnswer = "AwaitingAnswer";

    /// <summary>Every state.</summary>
    public static readonly IReadOnlyList<string> All = [Draft, Queued, Assigned, Running, Stopped, AwaitingAnswer, InReview, Done, Failed, Cancelled];

    /// <summary>States in which a task occupies its worker, which runs one task at a time.</summary>
    public static readonly IReadOnlyList<string> OccupyingWorker = [Assigned, Running];
}
