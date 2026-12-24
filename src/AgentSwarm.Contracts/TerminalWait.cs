namespace AgentSwarm.Contracts;

/// <summary>
/// What a worker says in a task's progress while the agent waits for a person at its terminal: the task stays running,
/// so these messages are how the master tells that it waits.
/// </summary>
public static class TerminalWait
{
    public const string Question = "Waiting for an answer in the herdr terminal.";

    /// <summary>Followed by what the agent asks permission for.</summary>
    public const string Permission = "Waiting in the herdr terminal: ";

    public static bool Is(string? message) =>
        message is not null && (message == Question || message.StartsWith(Permission, StringComparison.Ordinal));
}
