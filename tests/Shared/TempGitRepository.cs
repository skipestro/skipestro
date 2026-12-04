using System.Diagnostics;

namespace AgentSwarm.Tests.Shared;

/// <summary>A git repository with one commit in a temporary folder, deleted on dispose.</summary>
internal sealed class TempGitRepository : IDisposable
{
    public TempGitRepository()
    {
        Root = Path.Combine(Path.GetTempPath(), "agentswarm-tests", Guid.NewGuid().ToString("N"));
        RepositoryPath = Path.Combine(Root, "repo");
        WorkspaceRoot = Path.Combine(Root, "workspaces");
        Directory.CreateDirectory(RepositoryPath);

        Git("init", "--quiet");
        File.WriteAllText(Path.Combine(RepositoryPath, "README.md"), "# test\n");
        Git("add", "--all");
        Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "--quiet", "-m", "initial");
    }

    /// <summary>Folder holding the repository and the workspaces.</summary>
    public string Root { get; }

    public string RepositoryPath { get; }

    public string WorkspaceRoot { get; }

    /// <summary>Runs git in the repository and returns its trimmed output.</summary>
    public string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = RepositoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {error}");
        }

        return output.Trim();
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder does not fail a test.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }
}
