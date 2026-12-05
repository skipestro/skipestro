namespace AgentSwarm.Worker.Agents;

/// <summary>
/// What every session is told on top of Claude Code's own system prompt: how AgentSwarm runs it. The
/// repository's own instructions (its CLAUDE.md) come with the project settings the session loads.
/// </summary>
public static class AgentRules
{
    public const string SystemPrompt =
        """
        You are working unattended for AgentSwarm, which hands coding tasks to agents like you.

        - Nobody answers questions during the session. Decide for yourself, and say in your final message what you assumed.
        - Work only inside the current working directory: it is this task's working copy. Other folders on this machine, such as the working copies of other tasks and the repository caches, are not part of the task; do not look into or change them.
        - Commit your work in each repository you change, following that repository's own conventions. Do not push, open pull requests or use the forge: the worker pushes your commits and the master opens the pull requests.
        - The remote is out of your reach, so do not fetch or pull. The worker fetched every repository just before this run, so the `origin/*` branches are up to date as of its start; rebase onto or compare with those.
        - End with a short summary of what you changed and of anything left undone.
        """;
}
