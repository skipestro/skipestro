using System.Text;
using AgentSwarm.Worker.Components;

namespace AgentSwarm.Worker.Agents;

/// <summary>
/// What every session is told on top of its agent's own system prompt: how AgentSwarm runs it, and with which tools. The
/// repository's own instructions (such as its CLAUDE.md) the agent reads by itself.
/// </summary>
public static class AgentRules
{
    public const string Text =
        """
        You are working for AgentSwarm, which hands coding tasks to agents like you.

        - Work only inside the current working directory: it is this task's working copy. Other folders on this machine, such as the working copies of other tasks and the repository caches, are not part of the task; do not look into or change them. Scratch files that are not part of the result go into a new folder of the system's temporary folder; delete it when you are done.
        - Commit your work in each repository you change, following that repository's own conventions. If the task needs no changes, such as a question or an investigation, commit nothing: your final message is the result then. Do not make a change only to have something to commit. Do not push, open pull requests or use the forge: the worker pushes your commits and the master opens the pull requests.
        - The remote is out of your reach, so do not fetch or pull. The worker fetched every repository just before this run, so the `origin/*` branches are up to date as of its start; rebase onto or compare with those.
        - End with a short summary of what you changed and of anything left undone. If you changed nothing, give the full answer or findings instead: nobody sees the rest of your session.
        """;

    private const string ToolsText =
        """
        This worker has the tools below. Use them rather than others of their kind you may find on the machine, unless the repository's own instructions say otherwise. If one you need does not work, say so in your final summary.
        """;

    /// <summary>The rules, and the tools if there are any.</summary>
    public static string With(IReadOnlyList<InstalledTool> tools)
    {
        if (tools.Count == 0)
        {
            return Text;
        }

        var text = new StringBuilder(Text).Append("\n\n").Append(ToolsText).Append('\n');
        foreach (var tool in tools)
        {
            text.Append("\n- ").Append(tool.Name);
            if (tool.Description is not null)
            {
                text.Append(": ").Append(tool.Description);
            }

            // Indented, so that it stays a part of the tool's item whatever it holds.
            foreach (var line in tool.Usage?.ReplaceLineEndings("\n").Split('\n') ?? [])
            {
                text.Append('\n').Append(line.Length > 0 ? "  " : "").Append(line);
            }
        }

        return text.Append('\n').ToString();
    }
}
