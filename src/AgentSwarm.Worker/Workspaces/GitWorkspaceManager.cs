using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Workspaces;

/// <summary>A task's working copy: a git worktree on the task's own branch.</summary>
public sealed record Workspace(string Path, string Branch);

/// <summary>Creates one git worktree per task and commits what the agent leaves behind.</summary>
public sealed class GitWorkspaceManager(IOptions<WorkerOptions> options)
{
    public static string BranchFor(string taskId) => $"agent/{taskId}";

    /// <summary>
    /// Returns the task's worktree, creating it from the repository's current HEAD on first use.
    /// A re-run after a crash reuses the existing worktree and branch.
    /// </summary>
    public async Task<Workspace> PrepareAsync(string repository, string taskId, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.Repositories.TryGetValue(repository, out var repositoryPath))
        {
            throw new InvalidOperationException($"Repository '{repository}' is not configured on this worker.");
        }

        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(settings.WorkspaceRoot, taskId));
        var branch = BranchFor(taskId);
        if (Directory.Exists(System.IO.Path.Combine(path, ".git")) || File.Exists(System.IO.Path.Combine(path, ".git")))
        {
            return new Workspace(path, branch);
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var branchExists = (await GitAsync(repositoryPath, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], cancellationToken, allowFailure: true)).ExitCode == 0;
        if (branchExists)
        {
            await GitAsync(repositoryPath, ["worktree", "add", path, branch], cancellationToken);
        }
        else
        {
            await GitAsync(repositoryPath, ["worktree", "add", "-b", branch, path, "HEAD"], cancellationToken);
        }

        return new Workspace(path, branch);
    }

    /// <summary>Commits any uncommitted change in the workspace. Returns the branch head.</summary>
    public async Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var settings = options.Value;
        await GitAsync(workspace.Path, ["add", "--all"], cancellationToken);
        var status = await GitAsync(workspace.Path, ["status", "--porcelain"], cancellationToken);
        if (!string.IsNullOrWhiteSpace(status.Output))
        {
            await GitAsync(workspace.Path, ["-c", $"user.name={settings.GitAuthorName}", "-c", $"user.email={settings.GitAuthorEmail}", "commit", "--quiet", "-m", message], cancellationToken);
        }

        return (await GitAsync(workspace.Path, ["rev-parse", "HEAD"], cancellationToken)).Output.Trim();
    }

    private static async Task<(int ExitCode, string Output)> GitAsync(
        string workingDirectory,
        string[] arguments,
        CancellationToken cancellationToken,
        bool allowFailure = false)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        if (process.ExitCode != 0 && !allowFailure)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed with exit code {process.ExitCode}: {(await error).Trim()}");
        }

        return (process.ExitCode, await output);
    }
}
