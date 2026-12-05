using System.Globalization;
using AgentSwarm.Contracts;

namespace AgentSwarm.Master.Components;

/// <summary>How the pages show numbers, times and states.</summary>
internal static class Format
{
    public static string Cost(decimal? cost) => cost is null ? "–" : cost.Value.ToString("$0.00", CultureInfo.InvariantCulture);

    public static string Count(long? value) => value is null ? "–" : value.Value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Time(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string AgentAuth(AgentAuth auth) => auth switch
    {
        Contracts.AgentAuth.ApiKey => "API key",
        Contracts.AgentAuth.SubscriptionToken => "subscription token",
        Contracts.AgentAuth.SubscriptionLogin => "subscription login",
        _ => "none: gets no tasks",
    };

    public static string StatusClass(string status) => $"status status-{status.ToLowerInvariant()}";
}
