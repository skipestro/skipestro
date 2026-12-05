using AgentSwarm.Master.Components;
using AgentSwarm.Master.Tasks;

namespace AgentSwarm.Master.Tests;

public sealed class EventGroupsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 17, 12, 0, TimeSpan.Zero);

    [Fact]
    public void Consecutive_tool_calls_become_one_line_at_the_time_of_the_last_with_counted_tools_in_first_call_order()
    {
        var events = Events(("ToolUse", "Bash"), ("ToolUse", "Read"), ("ToolUse", "Bash"), ("ToolUse", "Bash"));

        var line = Assert.Single(EventGroups.Group(events));

        Assert.Equal("ToolUse", line.Kind);
        Assert.Equal("Bash ×3, Read", line.Summary);
        Assert.Equal(events[^1].OccurredAt, line.OccurredAt);
        Assert.Equal(events[^1].Id, line.Id);
    }

    [Fact]
    public void Other_events_split_the_tool_calls_and_stay_as_they_are()
    {
        var events = Events(("Started", null), ("ToolUse", "Bash"), ("AgentMessage", "Looking around."), ("ToolUse", "Read"), ("ToolUse", "Edit"));

        var lines = EventGroups.Group(events);

        Assert.Equal(
            [("Started", null), ("ToolUse", "Bash"), ("AgentMessage", "Looking around."), ("ToolUse", "Read, Edit")],
            lines.Select(l => (l.Kind, l.Summary)).ToList());
        Assert.Same(events[2], lines[2]);
    }

    [Fact]
    public void No_events_make_no_lines() => Assert.Empty(EventGroups.Group([]));

    private static List<TaskEventView> Events(params (string Kind, string? Summary)[] events) =>
        events.Select((e, i) => new TaskEventView(i + 1, e.Kind, e.Summary, Start.AddSeconds(i))).ToList();
}
