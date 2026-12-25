using System.Diagnostics;

namespace AgentSwarm.Tests.Shared;

/// <summary>
/// A git repository with one commit in a temporary folder, deleted on dispose. Tests use it as the
/// remote that workers clone from and push to.
/// </summary>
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
        DefaultBranch = Git("symbolic-ref", "--short", "HEAD");
    }

    /// <summary>The branch the initial commit is on, which depends on git's version and settings.</summary>
    public string DefaultBranch { get; }

    /// <summary>Folder holding the repository and the workspaces.</summary>
    public string Root { get; }

    public string RepositoryPath { get; }

    public string WorkspaceRoot { get; }

    /// <summary>This repository as a task sees it, under the given catalog name.</summary>
    public AgentSwarm.Contracts.TaskRepository AsTaskRepository(string name = "app") => new(name, RepositoryPath, DefaultBranch, "agent/t1");

    /// <summary>Commits a file directly on the remote, as someone else would.</summary>
    public void CommitFile(string branch, string fileName, string content)
    {
        Git("checkout", "--quiet", branch);
        File.WriteAllText(Path.Combine(RepositoryPath, fileName), content);
        Git("add", "--all");
        Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "--quiet", "-m", $"add {fileName}");
    }

    /// <summary>Runs git in the repository and returns its trimmed output.</summary>
    public string Git(params string[] arguments) => Run(RepositoryPath, arguments);

    /// <summary>Runs git in a folder and returns its trimmed output.</summary>
    public static string Run(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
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
