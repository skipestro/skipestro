using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentSwarm.Contracts;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Workspaces;

/// <summary>One repository of a task's working copy: a git worktree on the task's own branch.</summary>
/// <param name="Repository">Name of the repository in the master's catalog.</param>
/// <param name="Path">Folder of the worktree.</param>
/// <param name="Branch">The task branch, as the master named it, or <c>agent/&lt;task id&gt;</c>.</param>
/// <param name="BaseRef">The remote-tracking ref the task branch started from.</param>
public sealed record Workspace(string Repository, string Path, string Branch, string BaseRef);

/// <summary>
/// Builds a task's working copy from cached clones and pushes what the agent committed.
/// </summary>
/// <remarks>
/// Each repository has one bare clone under <c>cache/</c>, shared by every task; a task gets a
/// worktree from it under <c>tasks/&lt;task id&gt;</c>, on the task branch the master named, else on
/// <c>agent/&lt;task id&gt;</c>. Base
/// branches are only ever used through their remote-tracking refs, never checked out.
/// </remarks>
public sealed class GitWorkspaceManager(IOptions<WorkerOptions> options)
{
    // Clone, fetch and worktree changes touch the cache's own files; one at a time per repository.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _cacheLocks = new(StringComparer.Ordinal);

    /// <summary>The name of a task branch the master has not named.</summary>
    public static string BranchFor(string taskId) => $"agent/{taskId}";

    /// <summary>The task branch of a repository: the master's name for it, else one after the task's id.</summary>
    public static string BranchFor(TaskRepository repository, string taskId)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return repository.Branch ?? BranchFor(taskId);
    }

    /// <summary>Folder of the task's working copy; the root repository's worktree is here.</summary>
    public string TaskPath(string taskId) => Path.GetFullPath(Path.Combine(Root, "tasks", taskId));

    /// <summary>
    /// Returns the repository's worktree for the task, creating it on first use: from the task branch
    /// on the remote if an earlier run pushed one, from the fresh base branch otherwise. A worktree
    /// that already exists is reused as it is, uncommitted changes included; if it is still on the
    /// branch named after the task's id and the master has since named the branch, it moves to that name.
    /// </summary>
    public async Task<Workspace> PrepareAsync(TaskRepository repository, string taskId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var sshKey = SshKeyFor(repository.Name);
        var path = Path.GetFullPath(Path.Combine(TaskPath(taskId), repository.Path));
        var branch = BranchFor(repository, taskId);
        var baseRef = $"origin/{repository.BaseBranch}";
        var cache = CachePath(repository.Name);

        var cacheLock = _cacheLocks.GetOrAdd(repository.Name, _ => new SemaphoreSlim(1, 1));
        await cacheLock.WaitAsync(cancellationToken);
        try
        {
            await UpdateCacheAsync(repository, sshKey, cache, cancellationToken);
            await SetAuthorAsync(cache, repository.Author ?? CommitAuthor.Default, cancellationToken);
            if (File.Exists(Path.Combine(path, ".git")))
            {
                var workspace = new Workspace(repository.Name, path, branch, baseRef);
                await MoveToNamedBranchAsync(workspace, cache, sshKey, taskId, cancellationToken);
                return workspace;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (await RefExistsAsync(cache, $"refs/heads/{branch}", cancellationToken))
            {
                await GitAsync(cache, sshKey, ["worktree", "add", "--quiet", path, branch], cancellationToken);
            }
            else
            {
                var start = await RefExistsAsync(cache, $"refs/remotes/origin/{branch}", cancellationToken)
                    ? $"origin/{branch}"
                    : baseRef;
                await GitAsync(cache, sshKey, ["worktree", "add", "--quiet", "--no-track", "-b", branch, path, start], cancellationToken);
            }
        }
        finally
        {
            cacheLock.Release();
        }

        return new Workspace(repository.Name, path, branch, baseRef);
    }

    /// <summary>
    /// Puts a worktree still on the branch named after the task's id onto the name the master gave the branch
    /// since. Nothing was pushed under the old name, so the branch is renamed; but a name the remote already has
    /// is a branch to carry on, as it would be had the name come with the task, which is possible only while
    /// nothing was done under the old name.
    /// </summary>
    private async Task MoveToNamedBranchAsync(Workspace workspace, string cache, string? sshKey, string taskId, CancellationToken cancellationToken)
    {
        var current = (await GitAsync(workspace.Path, null, ["symbolic-ref", "--quiet", "--short", "HEAD"], cancellationToken, allowFailure: true)).Output.Trim();
        var temporary = BranchFor(taskId);
        if (current == workspace.Branch || current != temporary)
        {
            return;
        }

        if (!await RefExistsAsync(cache, $"refs/remotes/origin/{workspace.Branch}", cancellationToken))
        {
            await GitAsync(workspace.Path, null, ["branch", "-m", workspace.Branch], cancellationToken);
            return;
        }

        var ahead = await GitAsync(workspace.Path, null, ["rev-list", "--count", $"{workspace.BaseRef}..HEAD"], cancellationToken);
        if (int.Parse(ahead.Output.Trim(), CultureInfo.InvariantCulture) > 0 || await HasUncommittedChangesAsync(workspace, cancellationToken))
        {
            throw new InvalidOperationException(
                $"The branch '{workspace.Branch}' already exists on the remote of '{workspace.Repository}', and the work done before it " +
                "was named is not on it. Start the task again to carry that branch on, or give the task another name.");
        }

        await GitAsync(workspace.Path, sshKey, ["checkout", "--quiet", "--no-track", "-B", workspace.Branch, $"origin/{workspace.Branch}"], cancellationToken);
        await GitAsync(cache, null, ["branch", "-D", temporary], cancellationToken);
    }

    /// <summary>
    /// Makes git in the repository ignore the folders of other repositories nested in its worktrees, so
    /// that a workspace's members never show up as changes of its root. Recorded in the cache's
    /// <c>info/exclude</c>, which every worktree of the repository shares.
    /// </summary>
    public async Task ExcludeNestedAsync(string repository, IEnumerable<string> folders, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var patterns = folders.Select(f => $"/{f.Replace('\\', '/').Trim('/')}/").ToList();
        if (patterns.Count == 0)
        {
            return;
        }

        var cacheLock = _cacheLocks.GetOrAdd(repository, _ => new SemaphoreSlim(1, 1));
        await cacheLock.WaitAsync(cancellationToken);
        try
        {
            var exclude = Path.Combine(CachePath(repository), "info", "exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            var existing = File.Exists(exclude) ? await File.ReadAllLinesAsync(exclude, cancellationToken) : [];
            var missing = patterns.Where(p => !existing.Contains(p, StringComparer.Ordinal)).ToList();
            if (missing.Count > 0)
            {
                await File.AppendAllLinesAsync(exclude, missing, cancellationToken);
            }
        }
        finally
        {
            cacheLock.Release();
        }
    }

    /// <summary>
    /// A file as the repository's base branch has it, read from the cache: its blob id and its text; null if the
    /// base branch has no such file. The task branch never matters here.
    /// </summary>
    public async Task<(string BlobId, string Content)?> ReadFromBaseAsync(Workspace workspace, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var cache = CachePath(workspace.Repository);
        var id = await GitAsync(cache, null, ["rev-parse", "--verify", "--quiet", $"{workspace.BaseRef}:{path}"], cancellationToken, allowFailure: true);
        if (id.ExitCode != 0)
        {
            return null;
        }

        var blobId = id.Output.Trim();
        var content = await GitAsync(cache, null, ["cat-file", "blob", blobId], cancellationToken);
        return (blobId, content.Output);
    }

    /// <summary>True if the worktree has changes that are not committed, untracked files included.</summary>
    public async Task<bool> HasUncommittedChangesAsync(Workspace workspace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var status = await GitAsync(workspace.Path, SshKeyFor(workspace.Repository), ["status", "--porcelain"], cancellationToken);
        return !string.IsNullOrWhiteSpace(status.Output);
    }

    /// <summary>
    /// Pushes the task branch if it has commits its base lacks. Returns the pushed change, or null
    /// when there was nothing to push. The task branch belongs to the task, so a history the agent
    /// rewrote (a rebase onto the base branch) replaces the pushed one, but only with a lease: the remote
    /// branch must still be where this cache last saw it, or absent if it saw none, so a branch someone
    /// else moved makes the push fail. No other branch is ever pushed.
    /// </summary>
    public async Task<RepositoryChange?> PushAsync(Workspace workspace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var sshKey = SshKeyFor(workspace.Repository);
        var ahead = await GitAsync(workspace.Path, sshKey, ["rev-list", "--count", $"{workspace.BaseRef}..HEAD"], cancellationToken);
        if (int.Parse(ahead.Output.Trim(), CultureInfo.InvariantCulture) == 0)
        {
            return null;
        }

        // The cache fetched at the start of the run, and every push here moves the remote-tracking ref.
        var tracking = $"refs/remotes/origin/{workspace.Branch}";
        var expected = await RefExistsAsync(workspace.Path, tracking, cancellationToken)
            ? (await GitAsync(workspace.Path, null, ["rev-parse", tracking], cancellationToken)).Output.Trim()
            : "";
        await GitAsync(
            workspace.Path,
            sshKey,
            ["push", "--quiet", $"--force-with-lease=refs/heads/{workspace.Branch}:{expected}", "origin", $"HEAD:refs/heads/{workspace.Branch}"],
            cancellationToken);
        var head = await GitAsync(workspace.Path, sshKey, ["rev-parse", "HEAD"], cancellationToken);
        return new RepositoryChange(workspace.Repository, workspace.Branch, head.Output.Trim());
    }

    /// <summary>
    /// Removes the task's worktrees and local branches, members before the root. The pushed
    /// branches stay on the remotes.
    /// </summary>
    public async Task ReleaseAsync(IReadOnlyList<TaskRepository> repositories, string taskId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        foreach (var repository in repositories.OrderByDescending(r => r.Path.Length))
        {
            var cache = CachePath(repository.Name);
            if (!Directory.Exists(cache))
            {
                continue;
            }

            var sshKey = SshKeyFor(repository.Name);
            var path = Path.GetFullPath(Path.Combine(TaskPath(taskId), repository.Path));
            var cacheLock = _cacheLocks.GetOrAdd(repository.Name, _ => new SemaphoreSlim(1, 1));
            await cacheLock.WaitAsync(cancellationToken);
            try
            {
                if (Directory.Exists(path))
                {
                    await GitAsync(cache, sshKey, ["worktree", "remove", "--force", path], cancellationToken, allowFailure: true);
                }

                await GitAsync(cache, sshKey, ["worktree", "prune"], cancellationToken);
                // The branch named after the task's id too, in case the worktree never moved to the name given later.
                await GitAsync(cache, sshKey, ["branch", "-D", BranchFor(repository, taskId)], cancellationToken, allowFailure: true);
                if (repository.Branch is not null)
                {
                    await GitAsync(cache, sshKey, ["branch", "-D", BranchFor(taskId)], cancellationToken, allowFailure: true);
                }
            }
            finally
            {
                cacheLock.Release();
            }
        }

        DeleteDirectory(TaskPath(taskId));
    }

    private string Root => options.Value.WorkspaceRoot;

    private string CachePath(string repository) => Path.GetFullPath(Path.Combine(Root, "cache", $"{repository}.git"));

    private string? SshKeyFor(string repository) => options.Value.SshKeyFor(repository);

    /// <summary>
    /// Makes the given author, with this worker's id added to the name, sign the agent's commits in every
    /// worktree of the repository, which all share the cache's config.
    /// </summary>
    private async Task SetAuthorAsync(string cache, CommitAuthor author, CancellationToken cancellationToken)
    {
        await GitAsync(cache, null, ["config", "user.name", $"{author.Name} [{options.Value.Id}]"], cancellationToken);
        await GitAsync(cache, null, ["config", "user.email", author.Email], cancellationToken);
    }

    private async Task UpdateCacheAsync(TaskRepository repository, string? sshKey, string cache, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(cache))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await GitAsync(Root, sshKey, ["clone", "--bare", "--quiet", repository.RemoteUrl, cache], cancellationToken);
        }

        // A bare clone maps the remote's branches onto its own; remote-tracking refs keep them apart
        // from the task branches, which live here as local branches.
        await GitAsync(cache, sshKey, ["config", "remote.origin.url", repository.RemoteUrl], cancellationToken);
        await GitAsync(cache, sshKey, ["config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*"], cancellationToken);
        await GitAsync(cache, sshKey, ["fetch", "--quiet", "--prune", "origin"], cancellationToken);
    }

    private async Task<bool> RefExistsAsync(string repository, string reference, CancellationToken cancellationToken) =>
        (await GitAsync(repository, null, ["rev-parse", "--verify", "--quiet", reference], cancellationToken, allowFailure: true)).ExitCode == 0;

    private string SshCommand(string keyPath)
    {
        // GIT_SSH_COMMAND runs through a POSIX shell, also on Windows: forward slashes, quoted.
        static string Quote(string path) => $"\"{Path.GetFullPath(path).Replace('\\', '/')}\"";
        var knownHosts = Path.Combine(Root, "known_hosts");

        // The timeouts end a connection that went silent, which git would wait on forever.
        return $"ssh -i {Quote(keyPath)} -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile={Quote(knownHosts)}" +
            " -o ConnectTimeout=20 -o ServerAliveInterval=15 -o ServerAliveCountMax=4";
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    private async Task<(int ExitCode, string Output)> GitAsync(
        string workingDirectory,
        string? sshKey,
        string[] arguments,
        CancellationToken cancellationToken,
        bool allowFailure = false)
    {
        Directory.CreateDirectory(workingDirectory);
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

        // Never wait for a password or a host-key prompt.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (sshKey is not null)
        {
            start.Environment["GIT_SSH_COMMAND"] = SshCommand(sshKey);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        if (process.ExitCode != 0 && !allowFailure)
        {
            var reason = (await error).Trim();
            var message = $"git {string.Join(' ', arguments)} failed with exit code {process.ExitCode}: {reason}";
            throw RemoteUnreachableException.Explains(reason) ? new RemoteUnreachableException(message) : new InvalidOperationException(message);
        }

        return (process.ExitCode, await output);
    }
}
