using AgentSwarm.Master.Usage;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using Dapper;

namespace AgentSwarm.Master.Tests;

public sealed class UsageReportTests
{
    private static readonly TimeZoneInfo PlusThree = TimeZoneInfo.CreateCustomTimeZone("plus-three", TimeSpan.FromHours(3), "UTC+3", "UTC+3");
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_hour_of_the_period_gets_a_bucket_in_the_viewers_time_zone()
    {
        var summary = UsageReport.Build(
            [Hour(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero), "claude-opus-5-5", input: 10, cost: 40)],
            Now.AddHours(-24),
            Now,
            UsageGrouping.Hour,
            PlusThree);

        // 13:30 yesterday to 13:30 today in UTC+3: the hour that is running counts at both ends.
        Assert.Equal(25, summary.Buckets.Count);
        Assert.Equal(new DateTime(2026, 12, 4, 13, 0, 0), summary.Buckets[0].Start);
        Assert.Equal(new DateTime(2026, 12, 5, 13, 0, 0), summary.Buckets[^1].Start);
        var used = Assert.Single(summary.Buckets, b => b.Totals.Responses > 0);
        Assert.Equal(new DateTime(2026, 12, 5, 12, 0, 0), used.Start);
        Assert.Equal(10, used.Totals.Input);
    }

    [Fact]
    public void Hours_fall_into_the_day_they_are_on_in_the_viewers_time_zone()
    {
        var summary = UsageReport.Build(
            [
                Hour(new DateTimeOffset(2026, 12, 4, 20, 0, 0, TimeSpan.Zero), "claude-opus-5-5", input: 1, cost: 10),
                Hour(new DateTimeOffset(2026, 12, 4, 21, 0, 0, TimeSpan.Zero), "claude-opus-5-5", input: 2, cost: 20),
            ],
            Now.AddDays(-7),
            Now,
            UsageGrouping.Day,
            PlusThree);

        Assert.Equal(8, summary.Buckets.Count);
        Assert.Equal((1L, 2L), (Day(summary, 4).Input, Day(summary, 5).Input));
    }

    [Fact]
    public void Models_add_up_and_come_by_cost_and_a_cost_is_unknown_only_when_nothing_had_a_price()
    {
        var at = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
        var summary = UsageReport.Build(
            [
                Hour(at, "claude-haiku-5-5", input: 5, cost: 1),
                Hour(at.AddHours(-1), "claude-haiku-5-5", input: 5, cost: 1),
                Hour(at, "claude-opus-5-5", input: 1, cost: 100),
                Hour(at, "unpriced", input: 7, cost: null),
            ],
            Now.AddHours(-24),
            Now,
            UsageGrouping.Hour,
            TimeZoneInfo.Utc);

        Assert.Equal(["claude-opus-5-5", "claude-haiku-5-5", "unpriced"], summary.Models.Select(m => m.Model));
        Assert.Equal((10L, 2L), (summary.Models[1].Totals.Input, summary.Models[1].Totals.CostMicroUsd!.Value));
        Assert.Null(summary.Models[2].Totals.CostUsd);
        Assert.Equal(0.000102m, summary.Totals.CostUsd);
        Assert.Equal((4L, 1L), (summary.Totals.Responses, summary.Totals.UnpricedResponses));
    }

    [Fact]
    public async Task Report_sums_the_recorded_responses_of_the_period()
    {
        await using var db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        await using (var connection = await db.Database.OpenAsync(Ct))
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO tasks (id, repository, title, description, status, created_at, updated_at)
                VALUES ('t1', 'app', 'Fix', '', 'Running', '2026-12-01T00:00:00.0000000+00:00', '2026-12-01T00:00:00.0000000+00:00');
                INSERT INTO message_usage (task_id, message_id, at, model, input_tokens, cache_creation_tokens, cache_read_tokens, output_tokens, cost_micro_usd)
                VALUES ('t1', 'm1', '2026-12-05T09:10:00.0000000+00:00', 'claude-opus-5-5', 10, 20, 30, 40, 1000),
                       ('t1', 'm2', '2026-12-05T09:50:00.0000000+00:00', 'claude-opus-5-5', 1, 2, 3, 4, 100),
                       ('t1', 'm3', '2026-12-05T09:55:00.0000000+00:00', NULL, 1, 0, 0, 1, NULL),
                       ('t1', 'm4', '2026-12-01T09:00:00.0000000+00:00', 'claude-opus-5-5', 1000, 0, 0, 0, 5000);
                """);
        }

        var report = new UsageReport(db.Database, new ManualClock { Now = Now });
        var summary = await report.GetAsync(UsagePeriod.Day, UsageGrouping.Hour, TimeZoneInfo.Utc, Ct);

        var hour = Assert.Single(summary.Buckets, b => b.Totals.Responses > 0);
        Assert.Equal(new DateTime(2026, 12, 5, 9, 0, 0), hour.Start);
        Assert.Equal(new UsageTotals(12, 22, 33, 45, 1100, 3, 1), hour.Totals);
        Assert.Equal(["claude-opus-5-5", null], summary.Models.Select(m => m.Model));
    }

    [Theory]
    [InlineData(UsageGrouping.Day, false, "Dec 5")]
    [InlineData(UsageGrouping.Hour, false, "09:00")]
    [InlineData(UsageGrouping.Hour, true, "Dec 5 09:00")]
    public void Bars_are_labelled_by_day_or_hour(UsageGrouping grouping, bool spansDays, string expected) =>
        Assert.Equal(expected, UsageChart.Label(new DateTime(2026, 12, 5, 9, 0, 0), grouping, spansDays));

    private static UsageTotals Day(UsageSummary summary, int day) =>
        summary.Buckets.Single(b => b.Start == new DateTime(2026, 12, day)).Totals;

    private static UsageReport.HourUsage Hour(DateTimeOffset hour, string? model, long input, long? cost) =>
        new(hour, model, new UsageTotals(input, 0, 0, 0, cost, 1, cost is null ? 1 : 0));
}
