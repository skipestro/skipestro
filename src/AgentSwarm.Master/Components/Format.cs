using System.Globalization;

namespace AgentSwarm.Master.Components;

/// <summary>How the pages show numbers and times.</summary>
internal static class Format
{
    public static string Cost(decimal? cost) => cost is null ? "–" : cost.Value.ToString("$0.00", CultureInfo.InvariantCulture);

    public static string Count(long? value) => value is null ? "–" : value.Value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Time(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string StatusClass(string status) => $"status status-{status.ToLowerInvariant()}";
}
