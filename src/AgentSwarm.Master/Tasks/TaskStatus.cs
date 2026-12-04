namespace AgentSwarm.Master.Tasks;

/// <summary>States of a task, as in the lifecycle of the concept.</summary>
public static class SwarmTaskStatus
{
    public const string Queued = "Queued";
    public const string Assigned = "Assigned";
    public const string Running = "Running";

    /// <summary>The agent finished; its branch waits for a human. Merge detection comes with pull requests.</summary>
    public const string InReview = "InReview";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";

    /// <summary>States in which a task holds one of its worker's slots.</summary>
    public static readonly IReadOnlyList<string> HoldingSlot = [Assigned, Running];
}
