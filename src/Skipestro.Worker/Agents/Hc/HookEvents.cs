using System.Text.Json.Nodes;

namespace Skipestro.Worker.Agents.Hc;

/// <summary>
/// How a session in a terminal tells the worker what it does: its hooks run this program as
/// <c>Skipestro.Worker hook &lt;folder&gt;</c>, which leaves each hook's input as a file there for the worker to
/// collect. Files, unlike a connection to the worker, need no worker to be listening.
/// </summary>
internal static class HookEvents
{
    public const string Command = "hook";

    private static readonly string[] Events = ["SessionStart", "UserPromptSubmit", "MessageDisplay", "PreToolUse", "Notification", "Stop", "StopFailure"];

    private static string Program => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Skipestro.Worker.exe" : "Skipestro.Worker");

    /// <summary>The "hooks" of a session's settings, which make it write to <paramref name="folder"/>.</summary>
    public static object For(string folder)
    {
        // Hooks run in Git Bash on Windows, where a backslash would escape.
        var command = $"\"{Slashed(Program)}\" {Command} \"{Slashed(folder)}\"";
        return ForEach(new { type = "command", command });
    }

    /// <summary>The same for an agent that starts a hook's program itself, without a shell, when its arguments are given apart.</summary>
    public static object WithArguments(string folder) => ForEach(new { type = "command", command = Program, args = new[] { Command, folder } });

    private static Dictionary<string, object[]> ForEach(object hook) => Events.ToDictionary(e => e, _ => new object[] { new { hooks = new[] { hook } } });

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
