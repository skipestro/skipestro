using System.Text.RegularExpressions;

namespace Skipestro.Contracts;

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

    /// <summary>All core request/reply subjects workers register on.</summary>
    public const string AllRegistrations = "swarm.master.register.*";

    /// <summary>All core request/reply subjects on which versions of a worker on trial ask whether they would be taken in.</summary>
    public const string AllChecks = "swarm.master.check.*";

    /// <summary>All core request/reply subjects on which workers ask for what git signs in with.</summary>
    public const string AllGitSignIns = "swarm.master.git.*";

    /// <summary>All heartbeat subjects, which core NATS carries.</summary>
    public const string AllHeartbeats = "swarm.worker.*.hb";

    /// <summary>All subjects of what agents are writing, which core NATS carries.</summary>
    public const string AllDrafts = "swarm.worker.*.draft";

    public static string WorkerCommands(string workerId) => $"swarm.worker.{Token(workerId)}.cmd";

    public static string WorkerHeartbeat(string workerId) => $"swarm.worker.{Token(workerId)}.hb";

    public static string WorkerDraft(string workerId) => $"swarm.worker.{Token(workerId)}.draft";

    /// <summary>All events of one worker.</summary>
    public static string AllEventsOf(string workerId) => $"swarm.evt.{Token(workerId)}.>";

    public static string Registration(string workerId) => $"swarm.master.register.{Token(workerId)}";

    public static string Check(string workerId) => $"swarm.master.check.{Token(workerId)}";

    public static string GitSignIn(string workerId) => $"swarm.master.git.{Token(workerId)}";

    /// <summary>What the subjects of the replies to a worker start with, in place of the prefix all clients share: no worker is to read another's.</summary>
    public static string WorkerInbox(string workerId) => $"_INBOX_{Token(workerId)}";

    /// <summary>The worker a registration, a check or a request for git comes from, or null if the subject is none of these.</summary>
    public static string? RequestSender(string subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var parts = subject.Split('.');
        return parts is ["swarm", "master", "register" or "check" or "git", var id] && IsValidToken(id) ? id : null;
    }

    /// <summary>The worker an event comes from, or null if the subject is not one of events.</summary>
    public static string? EventSender(string subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var parts = subject.Split('.');
        return parts is ["swarm", "evt", var id, _] && IsValidToken(id) ? id : null;
    }

    /// <summary>The worker a heartbeat subject names, or null if the subject is no heartbeat subject.</summary>
    public static string? HeartbeatSender(string subject) => SenderOf(subject, "hb");

    /// <summary>The worker whose agent is writing, or null if the subject is not one of <see cref="AllDrafts"/>.</summary>
    public static string? DraftSender(string subject) => SenderOf(subject, "draft");

    private static string? SenderOf(string subject, string kind)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var parts = subject.Split('.');
        return parts is ["swarm", "worker", var id, var last] && last == kind && IsValidToken(id) ? id : null;
    }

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
