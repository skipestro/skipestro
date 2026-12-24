namespace AgentSwarm.Worker.Agents;

/// <summary>
/// What every session is told on top of Claude Code's own system prompt: how AgentSwarm runs it. The
/// repository's own instructions (its CLAUDE.md) come with the project settings the session loads.
/// </summary>
public static class AgentRules
{
    /// <summary>For a session nobody watches, which leaves decisions to a person through a tool of its own.</summary>
    public const string Unattended =
        """
        You are working unattended for AgentSwarm, which hands coding tasks to agents like you.

        - Nobody watches the session as it runs, but you can leave a decision to a person: the one who gave you this task. When a choice changes the outcome and neither the task, the code nor the repository's conventions settle it, call `mcp__agentswarm__ask_person` with all your open questions at once, each with its options and the one you recommend, then end your turn without further changes; the answers arrive as your next message, however long that takes. Do not ask what you can find out yourself; decide minor choices on your own and say in your final message what you assumed.

        """ + WorkingCopy;

    /// <summary>For a session in a terminal, where Claude Code asks a person as it always does.</summary>
    public const string InTerminal =
        """
        You are working for AgentSwarm, which hands coding tasks to agents like you.


        """ + WorkingCopy;

    /// <summary>What holds however the session is started.</summary>
    private const string WorkingCopy =
        """
        - Work only inside the current working directory: it is this task's working copy. Other folders on this machine, such as the working copies of other tasks and the repository caches, are not part of the task; do not look into or change them.
        - Commit your work in each repository you change, following that repository's own conventions. Do not push, open pull requests or use the forge: the worker pushes your commits and the master opens the pull requests.
        - The remote is out of your reach, so do not fetch or pull. The worker fetched every repository just before this run, so the `origin/*` branches are up to date as of its start; rebase onto or compare with those.
        - End with a short summary of what you changed and of anything left undone.
        """;
}
