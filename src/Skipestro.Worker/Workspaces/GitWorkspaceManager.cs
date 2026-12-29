using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;

namespace Skipestro.Worker.Workspaces;

/// <summary>One repository of a task's working copy: a git worktree on the task's own branch.</summary>
/// <param name="Repository">Name of the repository in the master's catalog.</param>
/// <param name="Path">Folder of the worktree.</param>
/// <param name="Branch">The task branch, as the master named it.</param>
/// <param name="BaseRef">The remote-tracking ref the task branch started from.</param>
/// <param name="TaskId">The task.</param>
/// <param name="RemoteUrl">Where the repository is cloned from and pushed to.</param>
public sealed record Workspace(string Repository, string Path, string Branch, string BaseRef, string TaskId, string RemoteUrl);

/// <summary>
/// Builds a task's working copy from cached clones and pushes what the agent committed.
/// </summary>
/// <remarks>
/// Each repository has one bare clone under <c>cache/</c>, shared by every task; a task gets a
/// worktree from it under <c>tasks/&lt;task id&gt;</c>, on the task branch the master named. Base
/// branches are only ever used through their remote-tracking refs, never checked out.
/// </remarks>
public sealed class GitWorkspaceManager(IOptions<WorkerOptions> options, IGitSignIns signIns)
{
    private const string PasswordVariable = "SKIPESTRO_GIT_PASSWORD";

    // The cache is shared with the sessions, so an agent could leave a hook there that sees the password of a later push.
    private static readonly string[] NoHooks = ["-c", "core.hooksPath=/dev/null"];

    // Clone, fetch and worktree changes touch the cache's own files; one at a time per repository.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _cacheLocks = new(StringComparer.Ordinal);

    /// <summary>Folder of the task's working copy; the root repository's worktree is here.</summary>
    public string TaskPath(string taskId) => Path.GetFullPath(Path.Combine(Root, "tasks", taskId));

    /// <summary>
    /// Returns the repository's worktree for the task, creating it on first use: from the task branch
    /// on the remote if an earlier run pushed one, from the fresh base branch otherwise. A worktree
    /// that already exists is reused as it is, uncommitted changes included.
    /// </summary>
    public async Task<Workspace> PrepareAsync(TaskRepository repository, string taskId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var access = await AccessAsync(taskId, repository.Name, repository.RemoteUrl, cancellationToken);
        var path = Path.GetFullPath(Path.Combine(TaskPath(taskId), repository.Path));
        var branch = repository.Branch;
        var baseRef = $"origin/{repository.BaseBranch}";
        var cache = CachePath(repository.Name);

        var cacheLock = _cacheLocks.GetOrAdd(repository.Name, _ => new SemaphoreSlim(1, 1));
        await cacheLock.WaitAsync(cancellationToken);
        try
        {
            await UpdateCacheAsync(repository, access, cache, cancellationToken);
            await RefuseLfsAsync(cache, repository.Name, baseRef, cancellationToken);
            await SetAuthorAsync(cache, repository.Author ?? CommitAuthor.Default, cancellationToken);
            if (File.Exists(Path.Combine(path, ".git")))
            {
                return new Workspace(repository.Name, path, branch, baseRef, taskId, repository.RemoteUrl);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (await RefExistsAsync(cache, $"refs/heads/{branch}", cancellationToken))
            {
                await GitAsync(cache, access, ["worktree", "add", "--quiet", path, branch], cancellationToken);
            }
            else
            {
                var start = await RefExistsAsync(cache, $"refs/remotes/origin/{branch}", cancellationToken)
                    ? $"origin/{branch}"
                    : baseRef;
                await GitAsync(cache, access, ["worktree", "add", "--quiet", "--no-track", "-b", branch, path, start], cancellationToken);
            }
        }
        finally
        {
            cacheLock.Release();
        }

        return new Workspace(repository.Name, path, branch, baseRef, taskId, repository.RemoteUrl);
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
        var status = await GitAsync(workspace.Path, null, ["status", "--porcelain"], cancellationToken);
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
        var ahead = await GitAsync(workspace.Path, null, ["rev-list", "--count", $"{workspace.BaseRef}..HEAD"], cancellationToken);
        if (int.Parse(ahead.Output.Trim(), CultureInfo.InvariantCulture) == 0)
        {
            return null;
        }

        await RefuseLfsAsync(workspace.Path, workspace.Repository, "HEAD", cancellationToken);

        // The cache fetched at the start of the run, and every push here moves the remote-tracking ref.
        var tracking = $"refs/remotes/origin/{workspace.Branch}";
        var expected = await RefExistsAsync(workspace.Path, tracking, cancellationToken)
            ? (await GitAsync(workspace.Path, null, ["rev-parse", tracking], cancellationToken)).Output.Trim()
            : "";
        await GitAsync(
            workspace.Path,
            await AccessAsync(workspace.TaskId, workspace.Repository, workspace.RemoteUrl, cancellationToken),
            ["push", "--quiet", $"--force-with-lease=refs/heads/{workspace.Branch}:{expected}", "origin", $"HEAD:refs/heads/{workspace.Branch}"],
            cancellationToken);
        var head = await GitAsync(workspace.Path, null, ["rev-parse", "HEAD"], cancellationToken);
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

            var path = Path.GetFullPath(Path.Combine(TaskPath(taskId), repository.Path));
            var cacheLock = _cacheLocks.GetOrAdd(repository.Name, _ => new SemaphoreSlim(1, 1));
            await cacheLock.WaitAsync(cancellationToken);
            try
            {
                if (Directory.Exists(path))
                {
                    await GitAsync(cache, null, ["worktree", "remove", "--force", path], cancellationToken, allowFailure: true);
                }

                await GitAsync(cache, null, ["worktree", "prune"], cancellationToken);
                await GitAsync(cache, null, ["branch", "-D", repository.Branch], cancellationToken, allowFailure: true);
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

    /// <summary>How a command that talks to the remote signs in, found anew each time: a run may outlast what the master gives.</summary>
    private async Task<Access> AccessAsync(string taskId, string repository, string remoteUrl, CancellationToken cancellationToken) =>
        new(options.Value.SshKeyFor(repository), await signIns.FindAsync(taskId, repository, remoteUrl, cancellationToken));

    /// <summary>
    /// Makes the given author, with this worker's id added to the name, sign the agent's commits in every
    /// worktree of the repository, which all share the cache's config.
    /// </summary>
    private async Task SetAuthorAsync(string cache, CommitAuthor author, CancellationToken cancellationToken)
    {
        await GitAsync(cache, null, ["config", "user.name", $"{author.Name} [{options.Value.Id}]"], cancellationToken);
        await GitAsync(cache, null, ["config", "user.email", author.Email], cancellationToken);
    }

    private async Task UpdateCacheAsync(TaskRepository repository, Access access, string cache, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(cache))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await GitAsync(Root, access, ["clone", "--bare", "--quiet", repository.RemoteUrl, cache], cancellationToken);
        }

        // A bare clone maps the remote's branches onto its own; remote-tracking refs keep them apart
        // from the task branches, which live here as local branches.
        await GitAsync(cache, null, ["config", "remote.origin.url", repository.RemoteUrl], cancellationToken);
        await GitAsync(cache, null, ["config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*"], cancellationToken);
        await GitAsync(cache, access, ["fetch", "--quiet", "--prune", "origin"], cancellationToken);
    }

    /// <summary>
    /// Git LFS sends its files by a hook, and none run here: a push would succeed and leave the files behind, to be deleted with the
    /// working copy.
    /// </summary>
    private async Task RefuseLfsAsync(string path, string repository, string reference, CancellationToken cancellationToken)
    {
        var found = await GitAsync(
            path, null, ["grep", "-l", "-E", "-e", "^[^#].*filter=lfs", reference, "--", ":(glob)**/.gitattributes"], cancellationToken, allowFailure: true);
        switch (found.ExitCode)
        {
            case 0:
                throw new InvalidOperationException($"The repository '{repository}' uses Git LFS, which Skipestro does not support: see {found.Output.Trim().ReplaceLineEndings(", ")}.");
            case not 1:
                throw new InvalidOperationException($"'{reference}' of the repository '{repository}' cannot be read; is there such a branch?");
        }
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

    /// <summary>
    /// Has git take the password from its environment, for the site it is good for only. A command line can be read by others, and what is
    /// in the config stays; the first setting takes out the helpers of the machine, which would keep the password.
    /// </summary>
    private static string[] SignInArguments(GitSignIn? signIn) =>
        signIn is null
            ? []
            : ["-c", "credential.helper=", "-c", $"credential.{signIn.Site}.helper=!f() {{ test \"$1\" = get && echo 'username={signIn.UserName}' && echo \"password=${PasswordVariable}\"; }}; f"];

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
        Access? access,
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
        foreach (var argument in (string[])[.. NoHooks, .. SignInArguments(access?.SignIn), .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        // Never wait for a password or a host-key prompt.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (access?.SshKey is { } sshKey)
        {
            start.Environment["GIT_SSH_COMMAND"] = SshCommand(sshKey);
        }

        if (access?.SignIn is { } signIn)
        {
            start.Environment[PasswordVariable] = signIn.Password;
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

    private sealed record Access(string? SshKey, GitSignIn? SignIn);
}
