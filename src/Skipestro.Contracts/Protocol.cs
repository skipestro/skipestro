namespace Skipestro.Contracts;

/// <summary>
/// Version of the master-worker protocol. The master refuses workers that speak another version.
/// </summary>
public static class Protocol
{
    public const int Version = 8;
}

/// <summary>
/// Values of <see cref="Envelope.Type"/>.
/// </summary>
public static class MessageTypes
{
    public const string AssignTask = "assign_task";
    public const string ContinueTask = "continue_task";
    public const string ReleaseTask = "release_task";
    public const string CancelTask = "cancel_task";
    public const string TellAgent = "tell_agent";
    public const string TaskProgress = "task_progress";
    public const string TaskResult = "task_result";
    public const string TaskUsage = "task_usage";
    public const string MessageRead = "message_read";
}
