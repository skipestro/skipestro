using System.Globalization;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Usage;

/// <summary>How the usage of a period is split into bars.</summary>
public enum UsageGrouping
{
    Hour,
    Day,
}

/// <summary>A span of time back from now that the usage page shows, with the grouping it starts with.</summary>
public sealed record UsagePeriod(string Key, string Title, TimeSpan Length, UsageGrouping Grouping)
{
    public static readonly UsagePeriod Day = new("24h", "24 hours", TimeSpan.FromHours(24), UsageGrouping.Hour);
    public static readonly UsagePeriod Week = new("7d", "7 days", TimeSpan.FromDays(7), UsageGrouping.Day);
    public static readonly UsagePeriod Month = new("30d", "30 days", TimeSpan.FromDays(30), UsageGrouping.Day);

    public static IReadOnlyList<UsagePeriod> Each { get; } = [Day, Week, Month];

    /// <summary>The period of a key, or the default one for an unknown or missing key.</summary>
    public static UsagePeriod Find(string? key) => Each.FirstOrDefault(p => p.Key == key) ?? Day;
}

/// <summary>Tokens by kind and what they cost, in millionths of a dollar; a cost is null when no response had a price.</summary>
public sealed record UsageTotals(long Input, long CacheWrite, long CacheRead, long Output, long? CostMicroUsd, long Responses, long UnpricedResponses)
{
    public static readonly UsageTotals None = new(0, 0, 0, 0, null, 0, 0);

    public long Tokens => Input + CacheWrite + CacheRead + Output;

    public decimal? CostUsd => CostMicroUsd / 1_000_000m;

    public UsageTotals Add(UsageTotals other) => new(
        Input + other.Input,
        CacheWrite + other.CacheWrite,
        CacheRead + other.CacheRead,
        Output + other.Output,
        CostMicroUsd is null && other.CostMicroUsd is null ? null : (CostMicroUsd ?? 0) + (other.CostMicroUsd ?? 0),
        Responses + other.Responses,
        UnpricedResponses + other.UnpricedResponses);
}

/// <summary>The usage of one bar: an hour or a day starting at <see cref="Start"/>, in the viewer's time zone.</summary>
public sealed record UsageBucket(DateTime Start, UsageTotals Totals);

/// <summary>The usage of one model in a period; the model is null for responses that named none.</summary>
public sealed record ModelUsage(string? Model, UsageTotals Totals);

/// <summary>A period's usage: a bucket for every hour or day of it, empty ones included, and its models.</summary>
public sealed record UsageSummary(UsageGrouping Grouping, IReadOnlyList<UsageBucket> Buckets, IReadOnlyList<ModelUsage> Models)
{
    public UsageTotals Totals => Buckets.Aggregate(UsageTotals.None, (total, bucket) => total.Add(bucket.Totals));
}

/// <summary>
/// The token usage recorded in <c>message_usage</c> over a period. SQL sums it per hour (in UTC) and model, which
/// keeps the rows few however many responses there were; the hours are then placed in the viewer's time zone.
/// </summary>
public sealed class UsageReport(SqliteDatabase database, TimeProvider clock)
{
    public async Task<UsageSummary> GetAsync(UsagePeriod period, UsageGrouping grouping, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(period);
        var now = clock.GetUtcNow();
        var from = now - period.Length;

        await using var connection = await database.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<HourRow>(
            """
            SELECT substr(at, 1, 13) AS Hour, model AS Model,
                   SUM(input_tokens) AS Input, SUM(cache_creation_tokens) AS CacheWrite,
                   SUM(cache_read_tokens) AS CacheRead, SUM(output_tokens) AS Output,
                   SUM(cost_micro_usd) AS CostMicroUsd, COUNT(*) AS Responses,
                   SUM(CASE WHEN cost_micro_usd IS NULL THEN 1 ELSE 0 END) AS UnpricedResponses
            FROM message_usage
            WHERE at >= @from
            GROUP BY substr(at, 1, 13), model
            """,
            new { from = from.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) });

        return Build(rows.Select(r => r.ToUsage()), from, now, grouping, zone);
    }

    /// <summary>Places hourly usage into the period's buckets in <paramref name="zone"/>.</summary>
    internal static UsageSummary Build(
        IEnumerable<HourUsage> hours,
        DateTimeOffset from,
        DateTimeOffset now,
        UsageGrouping grouping,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(hours);
        ArgumentNullException.ThrowIfNull(zone);
        var buckets = new SortedDictionary<DateTime, UsageTotals>();
        var last = Floor(TimeZoneInfo.ConvertTime(now, zone).DateTime, grouping);
        for (var start = Floor(TimeZoneInfo.ConvertTime(from, zone).DateTime, grouping); start <= last; start = Next(start, grouping))
        {
            buckets[start] = UsageTotals.None;
        }

        var models = new Dictionary<string, (string? Model, UsageTotals Totals)>(StringComparer.Ordinal);
        foreach (var hour in hours)
        {
            var start = Floor(TimeZoneInfo.ConvertTime(hour.Hour, zone).DateTime, grouping);
            buckets[start] = buckets.TryGetValue(start, out var totals) ? totals.Add(hour.Totals) : hour.Totals;
            var key = hour.Model ?? "";
            models[key] = (hour.Model, models.TryGetValue(key, out var model) ? model.Totals.Add(hour.Totals) : hour.Totals);
        }

        return new UsageSummary(
            grouping,
            [.. buckets.Select(b => new UsageBucket(b.Key, b.Value))],
            [.. models.Values.Select(m => new ModelUsage(m.Model, m.Totals)).OrderByDescending(m => m.Totals.CostMicroUsd ?? 0).ThenByDescending(m => m.Totals.Tokens)]);
    }

    private static DateTime Floor(DateTime time, UsageGrouping grouping) => grouping == UsageGrouping.Day
        ? time.Date
        : new DateTime(time.Year, time.Month, time.Day, time.Hour, 0, 0, time.Kind);

    private static DateTime Next(DateTime start, UsageGrouping grouping) =>
        grouping == UsageGrouping.Day ? start.AddDays(1) : start.AddHours(1);

    /// <summary>The usage of one model in one hour, which starts at <see cref="Hour"/>.</summary>
    internal sealed record HourUsage(DateTimeOffset Hour, string? Model, UsageTotals Totals);

    private sealed class HourRow
    {
        public string Hour { get; init; } = "";
        public string? Model { get; init; }
        public long Input { get; init; }
        public long CacheWrite { get; init; }
        public long CacheRead { get; init; }
        public long Output { get; init; }
        public long? CostMicroUsd { get; init; }
        public long Responses { get; init; }
        public long UnpricedResponses { get; init; }

        public HourUsage ToUsage() => new(
            DateTimeOffset.ParseExact(Hour, "yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            Model,
            new UsageTotals(Input, CacheWrite, CacheRead, Output, CostMicroUsd, Responses, UnpricedResponses));
    }
}
