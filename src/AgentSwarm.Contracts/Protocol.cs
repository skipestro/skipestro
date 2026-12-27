namespace AgentSwarm.Contracts;

/// <summary>
/// Version of the master-worker protocol. The master refuses workers that speak another version.
/// </summary>
public static class Protocol
{
    public const int Version = 5;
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
    public const string TaskProgress = "task_progress";
    public const string TaskResult = "task_result";
    public const string TaskUsage = "task_usage";
}
