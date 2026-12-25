using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentSwarm.Worker.Agents.Claude;

/// <summary>
/// Claude Code's own folder for the worker's sessions (<c>CLAUDE_CONFIG_DIR</c>). A session in a terminal opens with
/// dialogs that one without a terminal skips; what they would be answered is written there first, since
/// nobody is at the terminal then.
/// </summary>
internal static class ClaudeFolder
{
    public const string Variable = "CLAUDE_CONFIG_DIR";

    // As much of an API key as Claude Code keeps to recognize one it was allowed to use.
    private const int KeptKeyLength = 20;

    /// <summary>Lets a session start in the working copy, and with the API key if there is one.</summary>
    public static async Task PrepareAsync(string folder, string workingDirectory, string? apiKey, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, ".claude.json");
        var settings = File.Exists(path)
            ? JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken))!.AsObject()
            : [];

        settings["hasCompletedOnboarding"] = true;
        var projects = Child(settings, "projects");

        // A worktree is trusted by its own folder, but its imports are asked about under the repository's.
        foreach (var project in new[] { workingDirectory, await RepositoryAsync(workingDirectory, cancellationToken) })
        {
            if (project is not null)
            {
                var entry = Child(projects, Path.GetFullPath(project).Replace('\\', '/').TrimEnd('/'));
                entry["hasTrustDialogAccepted"] = true;

                // Shown, but not approved: files outside the working copy stay out of the session.
                entry["hasClaudeMdExternalIncludesWarningShown"] = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            var responses = Child(settings, "customApiKeyResponses");
            var kept = apiKey.Length > KeptKeyLength ? apiKey[^KeptKeyLength..] : apiKey;
            var approved = responses["approved"] as JsonArray ?? [];
            if (!approved.Any(k => (string?)k == kept))
            {
                approved.Add(kept);
            }

            responses["approved"] = approved.DeepClone();
            responses["rejected"] ??= new JsonArray();
        }

        var written = path + ".new";
        await File.WriteAllTextAsync(written, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        File.Move(written, path, overwrite: true);
    }

    private static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child)
        {
            return child;
        }

        child = [];
        parent[name] = child;
        return child;
    }

    /// <summary>The repository a worktree belongs to; null outside of git.</summary>
    private static async Task<string?> RepositoryAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("rev-parse");
        start.ArgumentList.Add("--git-common-dir");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        var output = (await process.StandardOutput.ReadToEndAsync(cancellationToken)).Trim();
        await errors;
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0 || output.Length == 0)
        {
            return null;
        }

        var common = Path.GetFullPath(output, workingDirectory);
        return Path.GetFileName(common) == ".git" ? Path.GetDirectoryName(common) : common;
    }
}
