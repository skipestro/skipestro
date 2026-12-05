using System.Globalization;
using Microsoft.FluentUI.AspNetCore.Components.Charts;

namespace AgentSwarm.Master.Usage;

/// <summary>A usage summary as the bars of a stacked chart: tokens by kind, with the cost as a line beside them.</summary>
internal static class UsageChart
{
    public static IReadOnlyList<VerticalStackedBarChartData> Bars(UsageSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        // Bars stand on a category axis: a time axis would place them by the instant, but in UTC.
        var spansDays = summary.Buckets.Count > 0 && summary.Buckets[0].Start.Date != summary.Buckets[^1].Start.Date;
        return
        [
            .. summary.Buckets.Select(bucket => new VerticalStackedBarChartData
            {
                XAxisPoint = Label(bucket.Start, summary.Grouping, spansDays),
                ChartData =
                [
                    Point("Input", bucket.Totals.Input, DataVizPalette.Color1, bucket, summary.Grouping),
                    Point("Cache write", bucket.Totals.CacheWrite, DataVizPalette.Color2, bucket, summary.Grouping),
                    Point("Cache read", bucket.Totals.CacheRead, DataVizPalette.Color3, bucket, summary.Grouping),
                    Point("Output", bucket.Totals.Output, DataVizPalette.Color4, bucket, summary.Grouping),
                ],
                LineData =
                [
                    new VerticalStackedBarChartLineDataPoint
                    {
                        Y = (double)(bucket.Totals.CostUsd ?? 0m),
                        Legend = "Cost, USD",
                        UseSecondaryYScale = true,
                        YAxisCalloutData = (bucket.Totals.CostUsd ?? 0m).ToString("$0.00", CultureInfo.InvariantCulture),
                    },
                ],
            }),
        ];
    }

    /// <summary>
    /// A bar's label: its day, or its hour, with the day when the period spans several, since each bar needs a
    /// label of its own.
    /// </summary>
    internal static string Label(DateTime start, UsageGrouping grouping, bool spansDays) => grouping switch
    {
        UsageGrouping.Day => start.ToString("MMM d", CultureInfo.InvariantCulture),
        _ when spansDays => start.ToString("MMM d HH':00'", CultureInfo.InvariantCulture),
        _ => start.ToString("HH':00'", CultureInfo.InvariantCulture),
    };

    private static VerticalStackedBarChartDataPoint Point(string legend, long tokens, DataVizPalette color, UsageBucket bucket, UsageGrouping grouping) => new()
    {
        Legend = legend,
        Data = tokens,
        Color = color,
        XAxisCalloutData = Label(bucket.Start, grouping, spansDays: true),
        YAxisCalloutData = tokens.ToString("N0", CultureInfo.InvariantCulture),
    };
}
