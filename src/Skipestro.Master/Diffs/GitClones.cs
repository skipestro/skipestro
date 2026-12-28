using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;
using Skipestro.Forges;
using Skipestro.Master.Catalog;
using Skipestro.Master.Forges;
using Skipestro.Master.Tunnels;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Diffs;

/// <summary>A commit on a branch, and the branch it is to be merged into.</summary>
/// <param name="Repository">The repository's name in the catalog.</param>
/// <param name="Branch">The branch the commit was pushed to.</param>
/// <param name="BaseBranch">The branch it is to be merged into.</param>
/// <param name="CommitSha">The commit.</param>
/// <param name="PullRequest">The number of its pull request, if there is one.</param>
public sealed record PushedCommit(string Repository, string Branch, string BaseBranch, string CommitSha, long? PullRequest);

/// <summary>Git could not do what a person asked to see; the message tells them why.</summary>
public sealed class GitException(string message) : Exception(message);

/// <summary>
/// The master's own clones of the catalog's repositories, one bare one each beside the database. They are only read from: what is
/// in them comes from the remote, and nothing is ever pushed.
/// </summary>
public sealed class GitClones(
    SqliteDatabase database,
    ICatalog catalog,
    IForgeRegistry forges,
    TunnelKey key,
    IOptions<MasterOptions> options,
    ILogger<GitClones> logger)
{
    private const string PasswordVariable = "SKIPESTRO_GIT_PASSWORD";

    // The first fetch of a large repository takes its time.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(15);

    private readonly string _root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database.FilePath))!, "clones");
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>Gets the commit and the present state of its base branch into the clone, which is made first if there is none.</summary>
    /// <exception cref="GitException">The commit cannot be had.</exception>
    public async Task FetchAsync(PushedCommit commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var repositoryLock = _locks.GetOrAdd(commit.Repository, _ => new SemaphoreSlim(1, 1));
        await repositoryLock.WaitAsync(cancellationToken);
        try
        {
            var path = ClonePath(commit.Repository);
            if (!File.Exists(Path.Combine(path, "HEAD")))
            {
                Directory.CreateDirectory(path);
                await ReadAsync(commit.Repository, ["init", "--bare", "--quiet"], cancellationToken);
            }

            await FetchLockedAsync(commit, cancellationToken);
        }
        finally
        {
            repositoryLock.Release();
        }
    }

    /// <summary>What git prints for a command that needs no remote.</summary>
    /// <exception cref="GitException">Git failed.</exception>
    public async Task<string> ReadAsync(string repository, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await RunAsync(repository, arguments, null, cancellationToken);
        return result.ExitCode == 0 ? result.Output : throw new GitException(result.Error);
    }

    /// <summary>The ref a base branch is kept under, as it was when last fetched.</summary>
    public static string BaseRef(string baseBranch) => $"refs/remotes/origin/{baseBranch}";

    private async Task FetchLockedAsync(PushedCommit commit, CancellationToken cancellationToken)
    {
        var (repository, baseBranch) = (commit.Repository, commit.BaseBranch);
        var toBase = $"+refs/heads/{baseBranch}:{BaseRef(baseBranch)}";
        var hadCommit = await HasAsync(repository, commit.CommitSha, cancellationToken);
        Remote remote;
        try
        {
            remote = await RemoteOfAsync(repository, cancellationToken);
        }
        catch (GitException ex) when (hadCommit)
        {
            logger.LogWarning("The clone of {Repository} is shown as it was last fetched: {Reason}", repository, ex.Message);
            return;
        }

        // A branch may be gone since the task ended. Its commit is then still with its pull request, if it had one.
        var failure = await FetchAsync(repository, remote, hadCommit ? [toBase] : [toBase, $"refs/heads/{commit.Branch}"], cancellationToken);
        if (failure is not null && !hadCommit && IsMissingRef(failure))
        {
            failure = await FetchAsync(repository, remote, [toBase], cancellationToken);
        }

        if (failure is null && !await HasAsync(repository, commit.CommitSha, cancellationToken) && commit.PullRequest is { } number)
        {
            failure = await FetchAsync(repository, remote, [$"refs/pull/{number}/head"], cancellationToken);
        }

        if (!await HasAsync(repository, commit.CommitSha, cancellationToken))
        {
            throw new GitException(failure is null || IsMissingRef(failure)
                ? $"The commit {commit.CommitSha[..Math.Min(10, commit.CommitSha.Length)]} is no longer on {commit.Branch}."
                : failure);
        }

        if (failure is not null)
        {
            if (!await HasAsync(repository, BaseRef(baseBranch), cancellationToken))
            {
                throw new GitException(failure);
            }

            logger.LogWarning("The clone of {Repository} is shown as it was last fetched: {Reason}", repository, failure);
        }
    }

    private static bool IsMissingRef(string failure) => failure.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase);

    private string ClonePath(string repository) => Path.Combine(_root, $"{repository}.git");

    private async Task<bool> HasAsync(string repository, string commit, CancellationToken cancellationToken) =>
        (await RunAsync(repository, ["cat-file", "-e", $"{commit}^{{commit}}"], null, cancellationToken)).ExitCode == 0;

    /// <summary>
    /// Where the master reads a repository. On a forge that is the forge's own address, with what the master signs in to it with; the
    /// catalog's is for the workers, whose keys it may need.
    /// </summary>
    private async Task<Remote> RemoteOfAsync(string repository, CancellationToken cancellationToken)
    {
        if (forges.Find(repository) is { } onForge)
        {
            try
            {
                var remote = await onForge.Forge.GetGitRemoteAsync(onForge.Project, cancellationToken);
                return new Remote(remote.Url, remote.SignIn, null);
            }
            catch (ForgeException ex)
            {
                throw new GitException(ex.Message);
            }
        }

        var url = catalog.Current.Repositories.GetValueOrDefault(repository)?.Url
            ?? throw new GitException($"The repository '{repository}' is not in the catalog.");
        return new Remote(url, null, TunnelPorts.IsSsh(url) ? await key.GetPublicKeyAsync(cancellationToken) : null);
    }

    /// <returns>Null if it succeeded, else why not.</returns>
    private async Task<string?> FetchAsync(string repository, Remote remote, IReadOnlyList<string> refs, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FetchTimeout);
        try
        {
            var result = await RunAsync(repository, ["fetch", "--quiet", "--no-tags", remote.Url, .. refs], remote, timeout.Token);
            return result.ExitCode == 0 ? null
                : remote.PublicKey is not null && result.Error.Contains("denied", StringComparison.OrdinalIgnoreCase)
                    ? $"{result.Error}\nThe server has to let the master's key read the repository: {remote.PublicKey}"
                : result.Error;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"The repository '{repository}' could not be fetched within {FetchTimeout.TotalMinutes:0} minutes.";
        }
    }

    private async Task<GitResult> RunAsync(string repository, IReadOnlyList<string> arguments, Remote? remote, CancellationToken cancellationToken)
    {
        var path = ClonePath(repository);
        if (!Directory.Exists(path))
        {
            throw new GitException($"The repository '{repository}' has not been fetched yet.");
        }

        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = path,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // The machine's credential helpers are left out: they would keep what the master signs in with.
        List<string> settings = ["-c", "credential.helper=", "-c", "gc.autoDetach=false"];
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (remote?.SignIn is { } signIn)
        {
            // Git takes the password from its environment: others can read a command line, and what is in a config stays.
            settings.AddRange(
                ["-c", $"credential.{signIn.Site}.helper=!f() {{ test \"$1\" = get && echo 'username={signIn.UserName}' && echo \"password=${PasswordVariable}\"; }}; f"]);
            start.Environment[PasswordVariable] = signIn.Password;
        }

        if (remote?.PublicKey is not null)
        {
            start.Environment["GIT_SSH_COMMAND"] = SshCommand();
        }

        foreach (var argument in settings.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Start(start);
        using var stop = cancellationToken.Register(() => Kill(process));
        ProcessJob.Add(process);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var result = new GitResult(await output, (await error).Trim(), 0);
        await process.WaitForExitAsync(CancellationToken.None);
        cancellationToken.ThrowIfCancellationRequested();
        return result with { ExitCode = process.ExitCode };
    }

    private static Process Start(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new GitException("Git does not start on the master's machine.");
        }
        catch (Win32Exception ex)
        {
            throw new GitException($"Git does not start on the master's machine; it has to be on the PATH of all users ({ex.Message}).");
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Already gone.
        }
    }

    private string SshCommand()
    {
        // Git runs it through a POSIX shell, also on Windows: forward slashes, quoted.
        static string Quote(string path) => $"\"{path.Replace('\\', '/')}\"";

        // No ConnectTimeout: with it Windows' ssh 8.1 gives up on localhost when nothing answers over IPv6, without trying IPv4.
        return $"{Quote(TunnelOptions.Program(options.Value.Tunnels.SshCommand, "ssh"))} -F none -i {Quote(key.PrivateKeyPath)} -o IdentitiesOnly=yes -o BatchMode=yes" +
            $" -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile='{Quote(Path.Combine(_root, "known_hosts"))}'" +
            " -o ServerAliveInterval=15 -o ServerAliveCountMax=4";
    }

    /// <summary>An address to fetch from, with what to sign in with, or the public half of the key that ssh shows there.</summary>
    private sealed record Remote(string Url, GitSignIn? SignIn, string? PublicKey);

    private sealed record GitResult(string Output, string Error, int ExitCode);
}
