using System.Globalization;
using AgentSwarm.Contracts;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using Microsoft.FluentUI.AspNetCore.Components;

namespace AgentSwarm.Master.Components;

/// <summary>How the pages show numbers, times and states.</summary>
internal static class Format
{
    public static string Cost(decimal? cost) => cost is null ? "–" : cost.Value.ToString("$0.00", CultureInfo.InvariantCulture);

    public static string Count(long? value) => value is null ? "–" : value.Value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A token count rounded to thousands or millions with one decimal at most: <c>950</c>, <c>12.3k</c>, <c>2.3M</c>, <c>2M</c>.</summary>
    public static string Tokens(long? value)
    {
        if (value is null)
        {
            return "–";
        }

        var n = value.Value;
        var abs = Math.Abs((decimal)n);
        if (abs < 1_000)
        {
            return n.ToString("N0", CultureInfo.InvariantCulture);
        }

        var (scaled, suffix) = abs < 1_000_000 ? (n / 1_000m, "k") : (n / 1_000_000m, "M");
        scaled = Math.Round(scaled, 1, MidpointRounding.AwayFromZero);
        if (suffix == "k" && Math.Abs(scaled) >= 1_000)
        {
            (scaled, suffix) = (scaled / 1_000m, "M");
        }

        return scaled.ToString("0.#", CultureInfo.InvariantCulture) + suffix;
    }

    public static string Time(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>How long ago a moment was, roughly: <c>just now</c>, <c>5 min ago</c>, <c>3 h ago</c>, <c>2 d ago</c>.</summary>
    public static string Ago(DateTimeOffset time, DateTimeOffset now)
    {
        var elapsed = now - time;
        return elapsed switch
        {
            { TotalMinutes: < 1 } => "just now",
            { TotalHours: < 1 } => $"{(int)elapsed.TotalMinutes} min ago",
            { TotalDays: < 1 } => $"{(int)elapsed.TotalHours} h ago",
            _ => $"{(int)elapsed.TotalDays} d ago",
        };
    }

    /// <summary>How long something took: <c>45 s</c>, <c>12 min</c>, <c>2 h 5 min</c>.</summary>
    public static string Duration(TimeSpan duration) => duration switch
    {
        { TotalMinutes: < 1 } => $"{Math.Max(0, (int)duration.TotalSeconds)} s",
        { TotalHours: < 1 } => $"{(int)duration.TotalMinutes} min",
        _ => $"{(int)duration.TotalHours} h {duration.Minutes} min",
    };

    /// <summary>The issue's number from its web address (<c>…/issues/12</c> → <c>#12</c>), or null.</summary>
    public static string? IssueNumber(string? issueUrl)
    {
        var last = issueUrl?.TrimEnd('/').Split('/')[^1];
        return last is not null && int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? $"#{last}" : null;
    }

    public static string ShortSha(string sha) => sha[..Math.Min(10, sha.Length)];

    public static string AgentAuth(AgentAuth auth) => auth switch
    {
        Contracts.AgentAuth.ApiKey => "API key",
        Contracts.AgentAuth.SubscriptionToken => "subscription token",
        Contracts.AgentAuth.SubscriptionLogin => "subscription login",
        _ => "none: gets no tasks",
    };

    /// <summary>A worker's state as words.</summary>
    public static string WorkerStateText(WorkerState state) => state switch
    {
        WorkerState.NoClaude => "No Claude",
        _ => state.ToString(),
    };

    /// <summary>The badge colour of a worker's state.</summary>
    public static BadgeColor WorkerStateColor(WorkerState state) => state switch
    {
        WorkerState.Busy or WorkerState.Starting => BadgeColor.Brand,
        WorkerState.NoClaude => BadgeColor.Warning,
        _ => BadgeColor.Informative,
    };

    /// <summary>An event's kind as words: <c>ReviewRequested</c> → <c>Review requested</c>, <c>Result:Failed</c> → <c>Result: Failed</c>.</summary>
    public static string EventKind(string kind) => kind switch
    {
        TaskEvents.ResultPrefix + nameof(TaskOutcome.AwaitingAnswers) => "Result: Asks a person",
        _ when TaskEvents.IsResult(kind) => "Result: " + kind[TaskEvents.ResultPrefix.Length..],
        "AgentMessage" => "Agent",
        "ToolUse" => "Tools",
        "SessionStarted" => "Session started",
        TaskEvents.ReviewRequested => "Review requested",
        TaskEvents.DraftQueued => "Draft queued",
        _ => kind,
    };

    /// <summary>A task status as words: <c>InReview</c> → <c>In review</c>.</summary>
    public static string StatusText(string status) => status switch
    {
        SwarmTaskStatus.InReview => "In review",
        SwarmTaskStatus.AwaitingAnswer => "Awaiting answer",
        _ => status,
    };

    /// <summary>The badge colour of a task status, by what it asks of a person.</summary>
    public static BadgeColor StatusColor(string status) => status switch
    {
        SwarmTaskStatus.Assigned or SwarmTaskStatus.Running => BadgeColor.Brand,
        SwarmTaskStatus.Stopped or SwarmTaskStatus.AwaitingAnswer => BadgeColor.Warning,
        SwarmTaskStatus.InReview => BadgeColor.Informative,
        SwarmTaskStatus.Done => BadgeColor.Success,
        SwarmTaskStatus.Failed => BadgeColor.Danger,
        _ => BadgeColor.Subtle,
    };
}
