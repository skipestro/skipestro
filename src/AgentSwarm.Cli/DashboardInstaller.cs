using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSwarm.HerdrMods;

namespace AgentSwarm.Cli;

/// <summary>
/// Puts the mod with the projects panel, the workers and the dashboard into this user's Herdr app, over an earlier copy.
/// The app starts its mods anew by itself when their files change.
/// </summary>
/// <param name="terminal">Where the person is told what was done.</param>
/// <param name="programs">Runs the app's command.</param>
/// <param name="command">The app's command.</param>
/// <param name="home">The app's folder.</param>
internal sealed class DashboardInstaller(ITerminal terminal, IPrograms programs, string command, string home)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The variable that names the app's folder, for the app too.</summary>
    public const string HomeVariable = "HERDR_APP_HOME";

    /// <summary>The app of its installer if it is there, since a terminal from before that lacks it on its PATH.</summary>
    public static string DefaultCommand()
    {
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "herdr-app", "herdr-app.exe");
        return File.Exists(installed) ? installed : "herdr-app";
    }

    public static string DefaultHome() =>
        Environment.GetEnvironmentVariable(HomeVariable) is { Length: > 0 } named
            ? named
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "herdr-app");

    /// <summary>The revision of the installed mod, empty for one that tells none; null if there is no mod.</summary>
    public string? Revision
    {
        get
        {
            var mod = Path.Combine(home, "mods", "projects");
            var path = Path.Combine(mod, "revision.txt");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : File.Exists(Path.Combine(mod, "mod.json")) ? "" : null;
        }
    }

    /// <summary>Installs the mod and sees to its places in the layout "projects". Safe to run again.</summary>
    public async Task InstallAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(home, "mods")))
        {
            throw new CliException($"No Herdr app in {home}. Start it once, or pass its folder with --app-home.");
        }

        try
        {
            CopyMod();
            var projects = Path.Combine(home, "projects.json");
            if (!File.Exists(projects))
            {
                terminal.Write($"List your projects in {projects}; AgentSwarm's README shows its form.");
            }

            await ArrangeAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"The dashboard was not installed: {ex.Message}");
        }
    }

    private void CopyMod()
    {
        var target = Path.Combine(home, "mods", "projects");
        Directory.CreateDirectory(target);
        // The revision comes last, so that a copy cut short is still told to be behind.
        KeyValuePair<string, string>[] files = [.. HerdrMod.Files, new("revision.txt", HerdrMod.Revision + "\n")];
        var changed = false;
        foreach (var (name, text) in files)
        {
            var path = Path.Combine(target, name);
            // Every file written starts the open copies of the mod anew.
            if (!File.Exists(path) || File.ReadAllText(path) != text)
            {
                File.WriteAllText(path, text);
                changed = true;
            }
        }

        terminal.Write(changed ? $"Installed the dashboard into {target}." : $"The dashboard in {target} is up to date.");
    }

    // The app's own layouts are read-only, so the panel goes into a copy of its default one.
    private async Task ArrangeAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(home, "layouts", "projects.json");
        if (!File.Exists(path))
        {
            var cloned = await programs.RunAsync(command, ["do", "layout.clone", "--name", "main", "--as", "projects"], cancellationToken);
            if (cloned.ExitCode != 0 || !File.Exists(path))
            {
                throw new CliException($"Herdr did not copy its layout; is the app running? {Ssh.Told(cloned)}".TrimEnd());
            }

            var fresh = Read(path);
            fresh["title"] = "Projects";
            var lists = SidebarLists(fresh)
                ?? throw new CliException($"Herdr's main layout has no list of spaces to put the projects above; add the mod to {path} by hand.");
            lists.Insert(0, new JsonObject
            {
                ["id"] = "projects",
                ["type"] = "block",
                ["size"] = new JsonObject { ["weight"] = 1 },
                ["content"] = new JsonObject { ["mod"] = "projects" },
            });
            Write(path, fresh);
            terminal.Write("Made the layout \"projects\"; ctrl-shift-l switches between layouts.");
        }

        var layout = Read(path);
        if (HasWorkers(layout))
        {
            return;
        }

        if (SidebarLists(layout) is not { } sidebar)
        {
            terminal.Write($$"""{{path}} has no lists in a side bar to put the workers below; add a block with the mod "projects" and the props { "view": "workers" } by hand.""");
            return;
        }

        sidebar.Add(new JsonObject
        {
            ["id"] = "workers",
            ["type"] = "block",
            ["size"] = new JsonObject { ["weight"] = 1 },
            ["min"] = 90,
            ["content"] = new JsonObject { ["mod"] = "projects", ["props"] = new JsonObject { ["view"] = "workers" } },
        });
        Write(path, layout);
        terminal.Write("Put the list of workers into the layout \"projects\".");
    }

    private static JsonObject Read(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new CliException($"{path} is no layout.");
        }
        catch (JsonException ex)
        {
            throw new CliException($"{path} cannot be read: {ex.Message}");
        }
    }

    private static void Write(string path, JsonObject layout) => File.WriteAllText(path, layout.ToJsonString(Indented) + "\n");

    /// <summary>The side bar's column of lists, or null in a layout that was made over.</summary>
    private static JsonArray? SidebarLists(JsonObject layout) =>
        Child(Child(layout, "sidebar"), "sidebar-lists")?["children"] as JsonArray;

    private static JsonObject? Child(JsonObject? parent, string id) =>
        (parent?["children"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => IsText(c["id"], id));

    private static bool HasWorkers(JsonNode? node) => node switch
    {
        JsonObject o => IsText(o["view"], "workers") || o.Any(p => HasWorkers(p.Value)),
        JsonArray a => a.Any(HasWorkers),
        _ => false,
    };

    private static bool IsText(JsonNode? node, string text) => node is JsonValue value && value.TryGetValue<string>(out var found) && found == text;
}
