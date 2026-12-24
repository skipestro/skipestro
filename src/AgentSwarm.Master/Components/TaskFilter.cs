using AgentSwarm.Master.Tasks;

namespace AgentSwarm.Master.Components;

/// <summary>The groups of tasks the task list shows, by what a person does with them.</summary>
internal sealed record TaskFilter(string Key, string Title, IReadOnlyList<string>? Statuses)
{
    /// <summary>Every task given to an agent and not finished yet, those waiting for a review included: what the list shows first.</summary>
    public static readonly TaskFilter Open = new(
        "open",
        "Open",
        [
            SwarmTaskStatus.Queued, SwarmTaskStatus.Assigned, SwarmTaskStatus.Running, SwarmTaskStatus.Stopped,
            SwarmTaskStatus.AwaitingAnswer, SwarmTaskStatus.InReview,
        ]);

    public static readonly TaskFilter Drafts = new("drafts", "Drafts", [SwarmTaskStatus.Draft]);

    public static readonly TaskFilter Review = new("review", "In review", [SwarmTaskStatus.InReview]);

    public static readonly TaskFilter Finished = new(
        "finished",
        "Finished",
        [SwarmTaskStatus.Done, SwarmTaskStatus.Failed, SwarmTaskStatus.Cancelled]);

    public static readonly TaskFilter All = new("all", "All", null);

    public static IReadOnlyList<TaskFilter> Each { get; } = [Open, Drafts, Review, Finished, All];

    /// <summary>The filter with this key; the open tasks for none or an unknown one.</summary>
    public static TaskFilter Find(string? key) => Each.FirstOrDefault(f => f.Key == key) ?? Open;

    public bool Matches(string status) => Statuses?.Contains(status) ?? true;

    public int CountIn(IReadOnlyDictionary<string, int> counts) =>
        counts.Where(c => Matches(c.Key)).Sum(c => c.Value);
}
