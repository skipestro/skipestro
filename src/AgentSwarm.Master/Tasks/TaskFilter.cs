namespace AgentSwarm.Master.Tasks;

/// <summary>The groups of tasks a list can be narrowed to, by what a person does with them.</summary>
internal sealed record TaskFilter(string Key, IReadOnlyList<string>? Statuses)
{
    public static IReadOnlyList<TaskFilter> Each { get; } =
    [
        // Every task given to an agent and not finished yet, those waiting for a review included.
        new("open",
        [
            SwarmTaskStatus.Queued, SwarmTaskStatus.Assigned, SwarmTaskStatus.Running, SwarmTaskStatus.Stopped,
            SwarmTaskStatus.InReview,
        ]),
        new("drafts", [SwarmTaskStatus.Draft]),
        new("review", [SwarmTaskStatus.InReview]),
        new("finished", [SwarmTaskStatus.Done, SwarmTaskStatus.Failed, SwarmTaskStatus.Cancelled]),
        new("all", null),
    ];

    public bool Matches(string status) => Statuses?.Contains(status) ?? true;
}
