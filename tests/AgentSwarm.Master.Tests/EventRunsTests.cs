using AgentSwarm.Master.Components;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Usage;

namespace AgentSwarm.Master.Tests;

public sealed class EventRunsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Each_start_after_a_started_run_opens_the_next_run_with_what_set_it_off()
    {
        var events = Events(
            ("Assigned", "w1"), ("Started", null), ("SessionStarted", "s-1"), ("SessionStarted", "s-2"), ("Result:Succeeded", null),
            ("ReviewRequested", "Rename it."), ("Started", null), ("SessionStarted", "s-2"), ("ToolUse", "Edit"));

        var runs = EventRuns.Split(events);

        Assert.Equal(2, runs.Count);
        Assert.Equal(["Assigned", "Started", "SessionStarted", "SessionStarted", "Result:Succeeded"], runs[0].Events.Select(e => e.Kind));
        Assert.Equal(("first run", "Succeeded"), (runs[0].Reason, runs[0].State));
        Assert.Equal(["s-1", "s-2"], runs[0].Sessions);
        Assert.Equal(Start.AddMinutes(1), runs[0].StartedAt);
        Assert.Equal(Start.AddMinutes(4), runs[0].EndedAt);
        Assert.Equal(("review", "Running", 2), (runs[1].Reason, runs[1].State, runs[1].Number));
        Assert.Equal(["s-2"], runs[1].Sessions);
    }

    [Fact]
    public void Masters_steps_after_a_result_stay_in_the_run_until_one_sets_the_task_going()
    {
        var events = Events(
            ("Started", null), ("Stopped", null), ("Result:Cancelled", null),
            ("Requeued", null), ("Assigned", "w2"), ("Started", null), ("Result:Failed", "Broke."),
            ("Retried", null));

        var runs = EventRuns.Split(events);

        Assert.Equal(3, runs.Count);
        Assert.Equal(["Started", "Stopped", "Result:Cancelled"], runs[0].Events.Select(e => e.Kind));
        Assert.Equal(["Requeued", "Assigned", "Started", "Result:Failed"], runs[1].Events.Select(e => e.Kind));
        Assert.Equal(("queued again", "Failed"), (runs[1].Reason, runs[1].State));
        Assert.Equal(("started again", "Waiting"), (runs[2].Reason, runs[2].State));
        Assert.Null(runs[2].StartedAt);
    }

    [Fact]
    public void Task_cancelled_after_its_review_ends_in_its_last_run()
    {
        var runs = EventRuns.Split(Events(("Assigned", "w1"), ("Started", null), ("Result:Succeeded", null), ("Cancelled", "PR closed.")));

        var run = Assert.Single(runs);
        Assert.Equal("Cancelled", run.Events[^1].Kind);
        Assert.Equal("Succeeded", run.Outcome);
    }

    [Fact]
    public void Each_response_counts_in_the_last_run_started_before_it()
    {
        // Events at minutes 0..6: run 1 starts at 1 and ends at 2, run 2 opens at 3 and starts at 4.
        var events = Events(
            ("Assigned", "w1"), ("Started", null), ("Result:Succeeded", null),
            ("ReviewRequested", "Rename it."), ("Started", null), ("Result:Succeeded", null), ("Retried", null));
        var usage = new[]
        {
            Response(0.5, 1, 100), // before any start: the first run that started
            Response(1.5, 10, 200),
            Response(3.5, 1000, null), // a late one of run 1, recorded before run 2 started
            Response(4.5, 10000, 300),
        };

        var runs = EventRuns.Split(events, usage);

        Assert.Equal(3, runs.Count);
        Assert.Equal((1011, 3L, 300L, 1L), (runs[0].Usage.Input, runs[0].Usage.Responses, runs[0].Usage.CostMicroUsd, runs[0].Usage.UnpricedResponses));
        Assert.Equal((10000, 1L, 300L), (runs[1].Usage.Input, runs[1].Usage.Responses, runs[1].Usage.CostMicroUsd));
        Assert.Same(UsageTotals.None, runs[2].Usage);
    }

    [Fact]
    public void Responses_without_a_started_run_count_nowhere()
    {
        var runs = EventRuns.Split(Events(("Assigned", "w1")), [Response(1, 5, 1)]);

        Assert.Equal(0, Assert.Single(runs).Usage.Responses);
    }

    [Fact]
    public void No_events_make_no_runs() => Assert.Empty(EventRuns.Split([]));

    private static ResponseUsageView Response(double minute, long input, long? cost) =>
        new(Start.AddMinutes(minute), new UsageTotals(input, 0, 0, 0, cost, 1, cost is null ? 1 : 0));

    private static List<TaskEventView> Events(params (string Kind, string? Summary)[] events) =>
        events.Select((e, i) => new TaskEventView(i + 1, e.Kind, e.Summary, Start.AddMinutes(i))).ToList();
}
