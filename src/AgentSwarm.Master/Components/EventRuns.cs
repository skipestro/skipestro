using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Usage;

namespace AgentSwarm.Master.Components;

/// <summary>
/// One run of a task: what set it off, its worker's work from <c>Started</c> to the result, and what the master
/// did with the task until the next run was set off.
/// </summary>
/// <param name="Number">The run's number, from 1.</param>
/// <param name="Events">Its events in their order.</param>
internal sealed record TaskRun(int Number, IReadOnlyList<TaskEventView> Events)
{
    /// <summary>The event that set the run off: a master's event, or the worker's start for a log without one.</summary>
    public TaskEventView Opener => Events[0];

    /// <summary>When its worker took it up, if it has yet.</summary>
    public DateTimeOffset? StartedAt => Events.FirstOrDefault(e => e.Kind == TaskEvents.Started)?.OccurredAt;

    /// <summary>The outcome its worker reported (<c>Succeeded</c>, <c>Failed</c>, <c>Cancelled</c>), or null while it has none.</summary>
    public string? Outcome => Events.LastOrDefault(e => TaskEvents.IsResult(e.Kind))?.Kind[TaskEvents.ResultPrefix.Length..];

    public DateTimeOffset? EndedAt => Events.LastOrDefault(e => TaskEvents.IsResult(e.Kind))?.OccurredAt;

    /// <summary>The agent sessions it ran, in order; a resumed session may come back under a new id.</summary>
    public IReadOnlyList<string> Sessions => Events
        .Where(e => e.Kind == TaskEvents.SessionStarted && !string.IsNullOrEmpty(e.Summary))
        .Select(e => e.Summary!)
        .Distinct(StringComparer.Ordinal)
        .ToList();

    /// <summary>The tokens and cost of the model responses recorded while it ran.</summary>
    public UsageTotals Usage { get; init; } = UsageTotals.None;

    /// <summary>Where it stands: its outcome, else running once started, else waiting for a worker.</summary>
    public string State => Outcome ?? (StartedAt is null ? "Waiting" : "Running");

    /// <summary>Why it ran, in a few words.</summary>
    public string Reason => Opener.Kind switch
    {
        TaskEvents.Retried => "started again",
        TaskEvents.Continued => "continued",
        TaskEvents.Requeued => "queued again",
        TaskEvents.ReviewRequested => "review",
        _ => Number == 1 ? "first run" : "started again",
    };
}

/// <summary>How the task page splits a task's events into its runs.</summary>
internal static class EventRuns
{
    /// <summary>
    /// The events split into runs, oldest first. A run opens with the first of the events that set a task
    /// going (an assignment, a retry, a continuation, a review sent back, the worker's start) after the run
    /// before it has started; everything else, the master's own steps after a result included, stays in the
    /// run it follows. Runs are told apart this way rather than by session id: one run may resume its session
    /// under a new id, and a continued task resumes the session of the run before.
    /// </summary>
    /// <remarks>
    /// A model response belongs to the last run its worker had started when it recorded the response: the worker
    /// stamps both, and the runs of a task never overlap. One recorded before any run started goes to the first
    /// run that did.
    /// </remarks>
    public static IReadOnlyList<TaskRun> Split(IReadOnlyList<TaskEventView> events, IReadOnlyList<ResponseUsageView>? usage = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var runs = new List<List<TaskEventView>>();
        var started = false;
        foreach (var item in events)
        {
            if (runs.Count == 0 || (started && TaskEvents.RunOpeners.Contains(item.Kind)))
            {
                runs.Add([]);
                started = false;
            }

            runs[^1].Add(item);
            started |= item.Kind == TaskEvents.Started;
        }

        var split = runs.Select((run, index) => new TaskRun(index + 1, run)).ToList();
        var begun = split.Where(r => r.StartedAt is not null).ToList();
        if (usage is null || begun.Count == 0)
        {
            return split;
        }

        var totals = begun.ToDictionary(r => r.Number, _ => UsageTotals.None);
        foreach (var response in usage)
        {
            var run = begun.LastOrDefault(r => r.StartedAt <= response.At) ?? begun[0];
            totals[run.Number] = totals[run.Number].Add(response.Usage);
        }

        return split.Select(r => totals.TryGetValue(r.Number, out var total) ? r with { Usage = total } : r).ToList();
    }
}
