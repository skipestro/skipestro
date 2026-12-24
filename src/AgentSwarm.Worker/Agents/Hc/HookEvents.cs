using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentSwarm.Worker.Agents.Hc;

/// <summary>
/// How a Claude Code session in a terminal tells the worker what it does: its hooks run this program as
/// <c>AgentSwarm.Worker hook &lt;folder&gt;</c>, which leaves each hook's input as a file there for the worker to
/// collect. Files, unlike a connection to the worker, need no worker to be listening.
/// </summary>
internal static class HookEvents
{
    public const string Command = "hook";

    private static readonly string[] Events = ["SessionStart", "PreToolUse", "Notification", "Stop", "StopFailure"];

    /// <summary>The settings a session is started with so that its hooks write to <paramref name="folder"/>.</summary>
    public static string Settings(string folder)
    {
        var program = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AgentSwarm.Worker.exe" : "AgentSwarm.Worker");

        // Claude Code runs hooks in Git Bash on Windows, where a backslash would escape.
        var command = $"\"{Slashed(program)}\" {Command} \"{Slashed(folder)}\"";
        return JsonSerializer.Serialize(new
        {
            hooks = Events.ToDictionary(e => e, _ => new[] { new { hooks = new[] { new { type = "command", command } } } }),

            // The repository's own MCP servers, which a session without a terminal loads without asking.
            enableAllProjectMcpServers = true,
        });
    }

    /// <summary>Stores one hook's input. Written under another name first, so that no half of it is collected.</summary>
    public static void Store(string folder, Stream input)
    {
        var name = $"{DateTime.UtcNow.Ticks:D20}-{Guid.NewGuid():N}";
        var partial = Path.Combine(folder, name + ".partial");
        using (var file = File.Create(partial))
        {
            input.CopyTo(file);
        }

        File.Move(partial, Path.Combine(folder, name + ".json"));
    }

    /// <summary>Takes the inputs stored since the last call, oldest first.</summary>
    public static IReadOnlyList<JsonNode> Collect(string folder)
    {
        var inputs = new List<JsonNode>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal).ToList())
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is { } input)
            {
                inputs.Add(input);
            }

            File.Delete(file);
        }

        return inputs;
    }

    private static string Slashed(string path) => path.Replace('\\', '/');
}
