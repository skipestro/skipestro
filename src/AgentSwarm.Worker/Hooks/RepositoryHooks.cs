using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Worker.Components;
using AgentSwarm.Worker.Workspaces;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Hooks;

/// <summary>
/// Runs the scripts a repository keeps for the worker under <c>.agentswarm/hooks/</c>, named by the event they
/// handle. The one there is, <c>provision-worker</c>, installs what the repository needs on the machine before a
/// session works on it.
/// </summary>
/// <remarks>
/// A hook is taken from the base branch, never from the task branch, so that what runs on the machine is what
/// was reviewed and merged. It runs only while it is new to this worker: a hook that succeeded is recorded with
/// its blob id and runs again once it changes. Hooks run one at a time, since two installers at once tend to
/// trip over each other, under the worker's own account and with a time limit.
/// </remarks>
public sealed partial class RepositoryHooks(
    SqliteDatabase database,
    GitWorkspaceManager workspaces,
    ComponentChecker components,
    IOptions<WorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<RepositoryHooks> logger) : IDisposable
{
    public const string ProvisionWorker = "provision-worker";

    /// <summary>Lines of the hook's output that a failure reports.</summary>
    private const int ReportedLines = 20;

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public void Dispose() => _oneAtATime.Dispose();

    /// <summary>
    /// Runs the repository's <c>provision-worker</c> hook if it has one this worker has not run yet. Throws
    /// <see cref="HookFailedException"/> if the hook fails or runs out of time.
    /// </summary>
    public async Task ProvisionAsync(Workspace workspace, string taskId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var hook = await workspaces.ReadFromBaseAsync(workspace, $".agentswarm/hooks/{ProvisionWorker}.ps1", cancellationToken);
        if (hook is null)
        {
            return;
        }

        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (await RecordedAsync(workspace.Repository, ProvisionWorker, cancellationToken) == hook.Value.BlobId)
            {
                return;
            }

            logger.LogInformation("Running hook {Hook} of repository {Repository} for task {TaskId}.", ProvisionWorker, workspace.Repository, taskId);
            await RunAsync(workspace, ProvisionWorker, hook.Value.Content, taskId, cancellationToken);
            await RecordAsync(workspace.Repository, ProvisionWorker, hook.Value.BlobId, cancellationToken);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private async Task RunAsync(Workspace workspace, string hook, string content, string taskId, CancellationToken cancellationToken)
    {
        // The hook runs from a copy outside the working copy: the agent's checkout of it may differ, and a file
        // of the worker's must never show up as a change of the repository.
        var folder = Path.GetFullPath(Path.Combine(options.Value.WorkspaceRoot, "hooks", workspace.Repository));
        Directory.CreateDirectory(folder);
        var script = Path.Combine(folder, $"{hook}.ps1");
        var logPath = Path.Combine(folder, $"{hook}.log");
        await File.WriteAllTextAsync(script, content, cancellationToken);

        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in await components.GetEnvironmentAsync(cancellationToken))
        {
            start.Environment[name] = value;
        }

        start.Environment["AGENTSWARM_REPOSITORY"] = workspace.Repository;
        start.Environment["AGENTSWARM_TASK_ID"] = taskId;

        var output = new List<string>();
        await using var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        await log.WriteLineAsync($"# {hook} of {workspace.Repository} for task {taskId}, started {timeProvider.GetUtcNow():O}");

        void Collect(string? line)
        {
            if (line is null)
            {
                return;
            }

            line = WithoutColours(line);
            lock (output)
            {
                output.Add(line);
                log.WriteLine(line);
            }
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned nothing.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new HookFailedException($"Hook {hook} of repository '{workspace.Repository}' could not start PowerShell 7 (pwsh): {ex.Message}");
        }

        using (process)
        {
            process.OutputDataReceived += (_, e) => Collect(e.Data);
            process.ErrorDataReceived += (_, e) => Collect(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var timeout = options.Value.HookTimeout;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timer.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
                throw new HookFailedException(
                    $"Hook {hook} of repository '{workspace.Repository}' did not finish within {Describe(timeout)}.{Tail(output)}");
            }

            // The exit comes before the last lines of output; this waits for them.
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new HookFailedException(
                    $"Hook {hook} of repository '{workspace.Repository}' failed with exit code {process.ExitCode}:{Tail(output)}");
            }
        }
    }

    private async Task<string?> RecordedAsync(string repository, string hook, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<string?>(
            "SELECT hash FROM provisioned_hooks WHERE repository = @repository AND hook = @hook",
            new { repository, hook });
    }

    private async Task RecordAsync(string repository, string hook, string hash, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO provisioned_hooks (repository, hook, hash, ran_at) VALUES (@repository, @hook, @hash, @now)
            ON CONFLICT (repository, hook) DO UPDATE SET hash = excluded.hash, ran_at = excluded.ran_at
            """,
            new { repository, hook, hash, now = timeProvider.GetUtcNow().ToString("O") });
    }

    private static string Tail(List<string> output)
    {
        lock (output)
        {
            var lines = output.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(ReportedLines).ToList();
            return lines.Count == 0 ? " (no output)" : "\n" + string.Join('\n', lines);
        }
    }

    internal static string Describe(TimeSpan timeout) =>
        timeout.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{timeout.TotalMinutes:0.#} minute{(timeout.TotalMinutes == 1 ? "" : "s")}")
            : string.Create(CultureInfo.InvariantCulture, $"{timeout.TotalSeconds:0.#} second{(timeout.TotalSeconds == 1 ? "" : "s")}");

    /// <summary>Plain text for logs and errors: PowerShell colours its error records even when its output is redirected.</summary>
    internal static string WithoutColours(string text) => AnsiEscape().Replace(text, "");

    // Escape sequences of terminal colours and cursor movement.
    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiEscape();
}

/// <summary>A repository hook failed; the message says which, how, and ends with the end of its output.</summary>
public sealed class HookFailedException : Exception
{
    public HookFailedException()
    {
    }

    public HookFailedException(string message)
        : base(message)
    {
    }

    public HookFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
