using System.Text.RegularExpressions;

namespace AgentSwarm.Contracts;

/// <summary>
/// Something a worker has that tasks may need: an agent, a tool such as Docker, or the platform it runs on.
/// <paramref name="Problem"/> is what keeps it from being used, as far as the worker can tell; a component with a problem
/// counts as missing. <paramref name="Detail"/> is for people only, such as how an agent signs in to its model,
/// and so is <paramref name="Icon"/>, the hash of its <see cref="ComponentIcon"/>.
/// </summary>
public sealed record WorkerComponent(string Name, string Kind, string? Version = null, string? Detail = null, string? Problem = null, string? Icon = null)
{
    /// <summary>What tasks run on: one names its agent, by <see cref="Name"/>.</summary>
    public const string AgentKind = "agent";
    public const string ToolKind = "tool";

    /// <summary>The worker's operating system or its processor's architecture.</summary>
    public const string PlatformKind = "platform";

    public bool Ready => Problem is null;

    public static WorkerComponent Agent(string name, string? detail = null, string? problem = null) =>
        new(name, AgentKind, Detail: detail, Problem: problem);
}

/// <summary>The names repositories ask for components by; the same on every worker.</summary>
public static partial class ComponentName
{
    /// <summary>Lower-case letters, digits, '.', '_' and '-', beginning with a letter or digit.</summary>
    public static bool IsValid(string? name) => name is not null && Pattern().IsMatch(name);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]*\z")]
    private static partial Regex Pattern();
}
