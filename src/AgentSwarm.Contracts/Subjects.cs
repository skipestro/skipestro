using System.Text.RegularExpressions;

namespace AgentSwarm.Contracts;

/// <summary>
/// NATS subjects and JetStream stream names. Every subject a worker writes to starts with
/// its own id, so its permissions can be granted as subject prefixes.
/// </summary>
public static partial class Subjects
{
    public const string CommandsStream = "COMMANDS";
    public const string EventsStream = "EVENTS";

    /// <summary>All subjects of the <see cref="CommandsStream"/>.</summary>
    public const string AllCommands = "swarm.worker.*.cmd";

    /// <summary>All subjects of the <see cref="EventsStream"/>.</summary>
    public const string AllEvents = "swarm.evt.>";

    /// <summary>Core request/reply subject for worker registration.</summary>
    public const string Register = "swarm.master.register";

    public static string WorkerCommands(string workerId) => $"swarm.worker.{Token(workerId)}.cmd";

    public static string TaskEvents(string workerId, string taskId) =>
        $"swarm.evt.{Token(workerId)}.{Token(taskId)}";

    /// <summary>
    /// Checks that an id can be used as one subject token: letters, digits, '-' and '_' only.
    /// </summary>
    public static bool IsValidToken(string value) => TokenPattern().IsMatch(value);

    private static string Token(string value) =>
        IsValidToken(value)
            ? value
            : throw new ArgumentException($"'{value}' cannot be used in a NATS subject.", nameof(value));

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex TokenPattern();
}
