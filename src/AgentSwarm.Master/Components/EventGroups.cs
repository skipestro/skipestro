using System.Globalization;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;

namespace AgentSwarm.Master.Components;

/// <summary>How the task page lists a task's events.</summary>
internal static class EventGroups
{
    private static readonly string ToolUse = nameof(ProgressKind.ToolUse);

    /// <summary>
    /// The events in their order, with each run of consecutive tool calls as one event: at the time of its
    /// last call, naming the tools in the order they were first called, each with its number of calls when
    /// it was called more than once (<c>Bash ×3, Read</c>).
    /// </summary>
    public static IReadOnlyList<TaskEventView> Group(IReadOnlyList<TaskEventView> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var lines = new List<TaskEventView>();
        for (var start = 0; start < events.Count;)
        {
            if (events[start].Kind != ToolUse)
            {
                lines.Add(events[start++]);
                continue;
            }

            var end = start;
            while (end + 1 < events.Count && events[end + 1].Kind == ToolUse)
            {
                end++;
            }

            var tools = events.Skip(start).Take(end - start + 1)
                .GroupBy(e => string.IsNullOrEmpty(e.Summary) ? "unknown tool" : e.Summary, StringComparer.Ordinal)
                .Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count().ToString(CultureInfo.InvariantCulture)}" : g.Key);
            lines.Add(events[end] with { Summary = string.Join(", ", tools) });
            start = end + 1;
        }

        return lines;
    }
}
