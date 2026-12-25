using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Hooks;
using AgentSwarm.Worker.Workspaces;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Execution;

/// <summary>
/// Runs pending tasks one at a time, oldest first: prepares the working copy, runs the
/// repositories' provisioning hooks, runs the agent, pushes what it committed and reports progress
/// and the result through the outbox. A session that asked a person questions pushes nothing: the
/// result carries the questions, and the answers continue it.
/// A task interrupted by a shutdown is run again on the next start; a finished task keeps its
/// working copy for a follow-up until the master releases it.
/// </summary>
public sealed class TaskExecutor(
    SqliteDatabase database,
    Outbox outbox,
    GitWorkspaceManager workspaces,
    RepositoryHooks hooks,
    IAgentRuntime runtime,
    IOptions<WorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<TaskExecutor> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long a working copy that could not be removed waits before the next attempt.</summary>
    internal static readonly TimeSpan ReleaseRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>How long a run waits before it tries a remote it could not reach again.</summary>
    internal TimeSpan RemoteRetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    // Working copies that could not be removed yet, by task, with the time of the next attempt.
    private readonly Dictionary<string, DateTimeOffset> _releaseRetries = new(StringComparer.Ordinal);

    // The runs in progress, by task, each with the source that stops it when the master asks to.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _stops = new(StringComparer.Ordinal);

    /// <summary>Longest agent text forwarded in one progress event.</summary>
    public const int MaxSummaryLength = 2000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await runtime.CloseLeftoversAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not look for sessions left by the last run.");
        }

        await ResumeInterruptedAsync(stoppingToken);

        Task? current = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // A round that fails is tried again on the next poll: stopping here would stop the
                // whole worker, its running task with it.
                try
                {
                    await ReleaseFinishedAsync(stoppingToken);
                    await CancelStoppingAsync(stoppingToken);

                    if (current is null || current.IsCompleted)
                    {
                        current = null;
                        // Claimed first: a stop that comes in before the run starts must find it running.
                        if (await NextPendingAsync(stoppingToken) is { } task && await ClaimAsync(task, stoppingToken))
                        {
                            current = RunGuardedAsync(task, stoppingToken);
                        }
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "A round of the task executor failed; trying again.");
                }

                await Task.Delay(PollInterval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            if (current is not null)
            {
                await current;
            }
        }
    }

    /// <summary>
    /// Runs one task to its end and reports it; a run the master asked to stop ends as cancelled, pushing
    /// nothing and keeping the working copy. Exposed for tests.
    /// </summary>
    internal async Task RunAsync(LocalTask task, CancellationToken shutdown)
    {
        using var stop = new CancellationTokenSource();
        _stops[task.TaskId] = stop;
        try
        {
            await RunCoreAsync(task, stop, shutdown);
        }
        finally
        {
            _stops.TryRemove(task.TaskId, out _);
        }
    }

    /// <summary>Cancels the runs of the tasks the master asked to stop. Exposed for tests.</summary>
    internal async Task CancelStoppingAsync(CancellationToken cancellationToken)
    {
        List<string> stopping;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            stopping = (await connection.QueryAsync<string>(
                "SELECT task_id FROM local_tasks WHERE status = @stopping",
                new { stopping = LocalTaskStatus.Stopping })).ToList();
        }

        foreach (var taskId in stopping)
        {
            if (_stops.TryGetValue(taskId, out var stop))
            {
                logger.LogInformation("Stopping task {TaskId}.", taskId);
                try
                {
                    await stop.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    // The run ended on its own just now.
                }
            }
        }
    }

    private async Task RunCoreAsync(LocalTask task, CancellationTokenSource stop, CancellationToken shutdown)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown, stop.Token);
        var cancellationToken = linked.Token;
        await InTransactionAsync(tx => SetStatusAndReportAsync(task, LocalTaskStatus.Running, tx, new TaskProgress(task.TaskId, ProgressKind.Started, Assignment: task.Assignment)), cancellationToken);

        var sessionId = task.SessionId;
        var turns = new TurnCount();
        try
        {
            if (!runtime.ProposesBranchNames && UnnamedBranches(task) is { Count: > 0 } nameless)
            {
                throw new InvalidOperationException(
                    "The task branch has no name, and sessions in herdr terminals cannot propose one: " +
                    string.Join("; ", nameless.Select(b => $"in '{b.Key}', {b.Value}")) +
                    ". Give the branch a name when creating the task, or use a branch template that always gives one.");
            }

            // Programs installed since the worker started, by a hook of an earlier task among others.
            SearchPath.Refresh();

            // Outer repositories first: a member's worktree goes inside its root's.
            var prepared = new List<Workspace>();
            foreach (var repository in task.Repositories.OrderBy(r => r.Path.Length))
            {
                prepared.Add(await WhenReachableAsync(task, repository.Name, () => workspaces.PrepareAsync(repository, task.TaskId, cancellationToken), cancellationToken));
                await workspaces.ExcludeNestedAsync(repository.Name, NestedFolders(repository, task.Repositories), cancellationToken);
            }

            // What the repositories need on this machine, before any session works on them.
            foreach (var workspace in prepared)
            {
                await hooks.ProvisionAsync(workspace, task.TaskId, cancellationToken);
            }

            var workingDirectory = workspaces.TaskPath(task.TaskId);
            var prompt = WithBranchNaming(task.NextMessage ?? Prompt(task), UnnamedBranches(task));
            var run = await RunSessionAsync(task, prompt, workingDirectory, sessionId, cancellationToken, shutdown);
            sessionId = run.SessionId;
            turns.Add(run.Final);
            var (outcome, error) = OutcomeOf(run.Final);
            var questions = run.Final?.Questions;

            // Nothing is pushed under a name a person has not chosen.
            if (outcome == TaskOutcome.Succeeded && !stop.IsCancellationRequested && UnnamedBranches(task).Count > 0)
            {
                (outcome, error, sessionId, questions) = await EnsureNamedAsync(task, workingDirectory, sessionId, turns, cancellationToken, shutdown);
            }

            if (outcome == TaskOutcome.Succeeded && !stop.IsCancellationRequested)
            {
                (outcome, error, sessionId, questions) = await EnsureCommittedAsync(task, prepared, workingDirectory, sessionId, turns, cancellationToken, shutdown);
            }

            // Once stopped, nothing is pushed, whatever the session made of the cancellation.
            if (stop.IsCancellationRequested)
            {
                (outcome, error) = (TaskOutcome.Cancelled, StoppedMessage);
            }

            // A session waiting for answers pushes nothing yet: its work goes on once they come.
            if (outcome != TaskOutcome.AwaitingAnswers)
            {
                questions = null;
            }

            var changes = new List<RepositoryChange>();
            if (outcome == TaskOutcome.Succeeded)
            {
                foreach (var workspace in prepared)
                {
                    if (await WhenReachableAsync(task, workspace.Repository, () => workspaces.PushAsync(workspace, cancellationToken), cancellationToken) is { } change)
                    {
                        changes.Add(change);
                    }
                }
            }

            await FinishAsync(
                task,
                new TaskResult(task.TaskId, outcome, changes, sessionId, turns.Value, error, questions, task.Assignment),
                cancellationToken);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            logger.LogInformation("Task {TaskId} interrupted by shutdown; it runs again on the next start.", task.TaskId);
            throw;
        }
        catch (Exception ex) when (stop.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Task {TaskId} stopped.", task.TaskId);

            // A session that started before the stop was recorded as its events came in.
            await using (var connection = await database.OpenAsync(CancellationToken.None))
            {
                sessionId ??= await connection.ExecuteScalarAsync<string?>("SELECT session_id FROM local_tasks WHERE task_id = @taskId", new { taskId = task.TaskId });
            }

            await FinishAsync(
                task,
                new TaskResult(task.TaskId, TaskOutcome.Cancelled, [], sessionId, turns.Value, StoppedMessage, Assignment: task.Assignment),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {TaskId} failed.", task.TaskId);
            await FinishAsync(
                task,
                new TaskResult(task.TaskId, TaskOutcome.Failed, [], sessionId, turns.Value, ex.Message, Assignment: task.Assignment),
                CancellationToken.None);
        }
    }

    /// <summary>
    /// The agent commits its own work. If it left changes uncommitted, its session gets one more
    /// turn asking for the commits; whatever is still uncommitted after that fails the task, unless
    /// that turn asked a person something, whose answers its work waits for.
    /// </summary>
    private async Task<(TaskOutcome Outcome, string? Error, string? SessionId, IReadOnlyList<AgentQuestion>? Questions)> EnsureCommittedAsync(
        LocalTask task,
        IReadOnlyList<Workspace> prepared,
        string workingDirectory,
        string? sessionId,
        TurnCount turns,
        CancellationToken cancellationToken,
        CancellationToken shutdown)
    {
        var dirty = await DirtyAsync(prepared, cancellationToken);
        if (dirty.Count == 0)
        {
            return (TaskOutcome.Succeeded, null, sessionId, null);
        }

        if (sessionId is null)
        {
            return (TaskOutcome.Failed, $"Uncommitted changes left in: {string.Join(", ", dirty)}.", sessionId, null);
        }

        logger.LogInformation("Task {TaskId} left uncommitted changes in {Repositories}; asking the agent to commit.", task.TaskId, dirty);
        var run = await RunSessionAsync(task, CommitRequest(dirty.Select(r => FolderOf(task, r)).ToList()), workingDirectory, sessionId, cancellationToken, shutdown);
        turns.Add(run.Final);
        var (outcome, error) = OutcomeOf(run.Final);
        if (outcome != TaskOutcome.Succeeded)
        {
            return (outcome, error, run.SessionId, run.Final?.Questions);
        }

        dirty = await DirtyAsync(prepared, cancellationToken);
        return dirty.Count == 0
            ? (TaskOutcome.Succeeded, null, run.SessionId, null)
            : (TaskOutcome.Failed, $"Uncommitted changes left in: {string.Join(", ", dirty)}.", run.SessionId, null);
    }

    /// <summary>
    /// A session that ended without proposing names for the task branches that have none gets one more turn asking
    /// for them; if it proposes none then either, the task fails.
    /// </summary>
    private async Task<(TaskOutcome Outcome, string? Error, string? SessionId, IReadOnlyList<AgentQuestion>? Questions)> EnsureNamedAsync(
        LocalTask task,
        string workingDirectory,
        string? sessionId,
        TurnCount turns,
        CancellationToken cancellationToken,
        CancellationToken shutdown)
    {
        var unnamed = UnnamedBranches(task);
        var failure = $"No name was proposed for the task branch in: {string.Join(", ", unnamed.Keys)}.";
        if (sessionId is null)
        {
            return (TaskOutcome.Failed, failure, sessionId, null);
        }

        logger.LogInformation("Task {TaskId} proposed no branch name for {Repositories}; asking the agent once more.", task.TaskId, unnamed.Keys);
        var run = await RunSessionAsync(task, BranchNamingReminder(unnamed), workingDirectory, sessionId, cancellationToken, shutdown);
        turns.Add(run.Final);
        var (outcome, error) = OutcomeOf(run.Final);
        return outcome == TaskOutcome.Succeeded
            ? (TaskOutcome.Failed, failure, run.SessionId, null)
            : (outcome, error, run.SessionId, run.Final?.Questions);
    }

    /// <summary>The repositories of the task whose branch has no name, each with why the master's template gave none.</summary>
    internal static IReadOnlyDictionary<string, string> UnnamedBranches(LocalTask task) =>
        task.Repositories
            .Where(r => r.Branch is null)
            .ToDictionary(r => r.Name, r => r.BranchReason ?? "the master gave it no name", StringComparer.Ordinal);

    /// <summary>The prompt, headed while a task branch has no name by what the agent is to do first.</summary>
    internal static string WithBranchNaming(string prompt, IReadOnlyDictionary<string, string> unnamed) =>
        unnamed.Count == 0
            ? prompt
            : "Before any other work, the task branch needs a name. The swarm's branch template gave none: " +
              string.Join("; ", unnamed.Select(b => $"in `{b.Key}`, {b.Value}")) + ". " +
              $"Look at how each of these repositories names its branches (its CLAUDE.md, CONTRIBUTING and docs, and `git branch -r`), " +
              $"propose names through `{ProposeBranchNameTool}` for each, and end your turn; you carry on with the task " +
              "under the name a person chooses.\n\n" + prompt;

    /// <summary>The turn that asks for the branch name proposals a session left out.</summary>
    internal static string BranchNamingReminder(IReadOnlyDictionary<string, string> unnamed) =>
        $"You have not proposed a name for the task branch in: {string.Join(", ", unnamed.Keys.Select(r => $"`{r}`"))}. " +
        $"Propose names through `{ProposeBranchNameTool}` for each now, then end your turn. Nothing is pushed until a person has chosen.";

    private const string ProposeBranchNameTool = "mcp__agentswarm__propose_branch_name";

    private async Task<(AgentEvent? Final, string? SessionId)> RunSessionAsync(
        LocalTask task,
        string prompt,
        string workingDirectory,
        string? resumeSessionId,
        CancellationToken cancellationToken,
        CancellationToken shutdown)
    {
        var sessionId = resumeSessionId;
        var unnamed = UnnamedBranches(task);
        var request = new AgentRunRequest(prompt, workingDirectory, resumeSessionId, task.Model, unnamed.Count == 0 ? null : unnamed, task.Title);
        await foreach (var agentEvent in runtime.RunAsync(request, cancellationToken))
        {
            if (agentEvent.IsFinal)
            {
                // A shutdown leaves the task to run again; a stop ends the run with what the session reported.
                shutdown.ThrowIfCancellationRequested();
                return (agentEvent, agentEvent.SessionId ?? sessionId);
            }

            if (agentEvent.Type == AgentEvent.SessionStarted)
            {
                sessionId = agentEvent.SessionId;
            }

            if (ToProgress(task, agentEvent) is { } progress)
            {
                await InTransactionAsync(tx => ReportProgressAsync(task, progress, tx), cancellationToken);
            }
            else if (ToUsage(task, agentEvent) is { } usage)
            {
                // Tokens spent count also when the run is being stopped.
                await InTransactionAsync(tx => outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskUsage, task.TaskId, usage), CancellationToken.None);
            }
        }

        shutdown.ThrowIfCancellationRequested();
        return (null, sessionId);
    }

    /// <summary>
    /// Does what needs a repository's remote, waiting for as long as the remote cannot be reached: a failed task
    /// loses its working copy, and with it commits not pushed yet. The task's log says once that it waits.
    /// </summary>
    private async Task<T> WhenReachableAsync<T>(LocalTask task, string repository, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        for (var reported = false; ; reported = true)
        {
            try
            {
                return await action();
            }
            catch (RemoteUnreachableException ex)
            {
                if (!reported)
                {
                    logger.LogWarning(ex, "Task {TaskId} waits until the remote of '{Repository}' can be reached.", task.TaskId, repository);
                    var message = Truncate($"The worker cannot reach the remote of '{repository}' and keeps trying. {ex.Message}");
                    await InTransactionAsync(
                        tx => ReportProgressAsync(task, new TaskProgress(task.TaskId, ProgressKind.AgentMessage, message, Assignment: task.Assignment), tx),
                        cancellationToken);
                }
            }

            await Task.Delay(RemoteRetryDelay, timeProvider, cancellationToken);
        }
    }

    private async Task<List<string>> DirtyAsync(IReadOnlyList<Workspace> prepared, CancellationToken cancellationToken)
    {
        var dirty = new List<string>();
        foreach (var workspace in prepared)
        {
            if (await workspaces.HasUncommittedChangesAsync(workspace, cancellationToken))
            {
                dirty.Add(workspace.Repository);
            }
        }

        return dirty;
    }

    /// <summary>The error of a run, or of a task not yet run, that a person stopped.</summary>
    internal const string StoppedMessage = "Stopped by a person.";

    private static (TaskOutcome Outcome, string? Error) OutcomeOf(AgentEvent? final) => final switch
    {
        { Type: AgentEvent.Result, IsError: not true, Questions.Count: > 0 } => (TaskOutcome.AwaitingAnswers, null),
        { Type: AgentEvent.Result, IsError: not true } => (TaskOutcome.Succeeded, null),
        { Type: AgentEvent.Cancelled } => (TaskOutcome.Cancelled, ErrorOf(final)),
        _ => (TaskOutcome.Failed, ErrorOf(final)),
    };

    /// <summary>Folders of the other repositories inside this one's worktree, relative to it.</summary>
    internal static IEnumerable<string> NestedFolders(TaskRepository outer, IEnumerable<TaskRepository> all)
    {
        var prefix = outer.Path.Length == 0 ? "" : outer.Path.Replace('\\', '/').TrimEnd('/') + "/";
        return all
            .Where(r => r != outer)
            .Select(r => r.Path.Replace('\\', '/'))
            .Where(p => p.Length > prefix.Length && p.StartsWith(prefix, StringComparison.Ordinal))
            .Select(p => p[prefix.Length..]);
    }

    /// <summary>
    /// The turn that asks for the commits a session left out. It names the folders inside the working
    /// copy rather than the repositories alone, which an agent once went looking for elsewhere on the
    /// machine, and keeps it inside the working copy.
    /// </summary>
    internal static string CommitRequest(IReadOnlyList<string> folders) =>
        $"Your changes are not all committed: these folders of your working copy have uncommitted changes: {string.Join(", ", folders.Select(f => $"`{f}`"))}. " +
        "Commit them there, following each repository's own commit conventions. Stay inside the current working directory: " +
        "other folders on this machine, such as the working copies of other tasks or the repository caches, are not part of this task, " +
        "so do not look into or change them.";

    /// <summary>A repository's folder inside the task's working copy, as the agent sees it: <c>./</c> for the root.</summary>
    private static string FolderOf(LocalTask task, string repository) =>
        task.Repositories.FirstOrDefault(r => r.Name == repository) is { Path.Length: > 0 } member
            ? member.Path.Replace('\\', '/').TrimEnd('/') + "/"
            : "./";

    /// <summary>
    /// Removes the working copies of the tasks the master released. One that cannot be removed yet, such
    /// as a folder a process of the ended session still holds, stays Releasing and is tried again later.
    /// Exposed for tests.
    /// </summary>
    internal async Task ReleaseFinishedAsync(CancellationToken cancellationToken)
    {
        List<LocalTask> releasing;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            releasing = (await connection.QueryAsync<LocalTaskRow>(
                $"{SelectTasks} WHERE status = @releasing",
                new { releasing = LocalTaskStatus.Releasing })).Select(r => r.ToTask()).ToList();
        }

        var now = timeProvider.GetUtcNow();
        foreach (var task in releasing)
        {
            if (_releaseRetries.TryGetValue(task.TaskId, out var retryAt) && now < retryAt)
            {
                continue;
            }

            try
            {
                await workspaces.ReleaseAsync(task.Repositories, task.TaskId, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _releaseRetries[task.TaskId] = now + ReleaseRetryDelay;
                logger.LogWarning(ex, "Could not release the working copy of task {TaskId}; trying again in {Delay}.", task.TaskId, ReleaseRetryDelay);
                continue;
            }

            _releaseRetries.Remove(task.TaskId);
            await using var connection = await database.OpenAsync(cancellationToken);
            await connection.ExecuteAsync(
                "DELETE FROM local_tasks WHERE task_id = @taskId AND status = @releasing",
                new { taskId = task.TaskId, releasing = LocalTaskStatus.Releasing });
            logger.LogInformation("Released the working copy of task {TaskId}.", task.TaskId);
        }
    }

    private async Task<bool> ClaimAsync(LocalTask task, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(
            "UPDATE local_tasks SET status = @running, updated_at = @now WHERE task_id = @taskId AND status = @pending",
            new { running = LocalTaskStatus.Running, pending = LocalTaskStatus.Pending, now = Now(), taskId = task.TaskId }) > 0;
    }

    private async Task RunGuardedAsync(LocalTask task, CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(task, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Left as Running; reset to Pending on the next start.
        }
    }

    private async Task ResumeInterruptedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var count = await connection.ExecuteAsync(
            "UPDATE local_tasks SET status = @pending WHERE status = @running",
            new { pending = LocalTaskStatus.Pending, running = LocalTaskStatus.Running });
        if (count > 0)
        {
            logger.LogInformation("Re-running {Count} task(s) interrupted by the last shutdown.", count);
        }

        // A run that was being stopped is over; the master waits to be told so.
        var stopped = (await connection.QueryAsync<LocalTaskRow>($"{SelectTasks} WHERE status = @stopping", new { stopping = LocalTaskStatus.Stopping })).Select(r => r.ToTask()).ToList();
        foreach (var task in stopped)
        {
            await FinishAsync(
                task,
                new TaskResult(task.TaskId, TaskOutcome.Cancelled, [], task.SessionId, Error: StoppedMessage, Assignment: task.Assignment),
                cancellationToken);
        }
    }

    private async Task<LocalTask?> NextPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<LocalTaskRow>(
            $"{SelectTasks} WHERE status = @pending ORDER BY created_at LIMIT 1",
            new { pending = LocalTaskStatus.Pending });
        return row?.ToTask();
    }

    private Task FinishAsync(LocalTask task, TaskResult result, CancellationToken cancellationToken) =>
        InTransactionAsync(
            async tx =>
            {
                await tx.Connection!.ExecuteAsync(
                    "UPDATE local_tasks SET status = CASE WHEN release_pending = 1 THEN @releasing ELSE @status END, session_id = COALESCE(@sessionId, session_id), next_message = NULL, updated_at = @now WHERE task_id = @taskId",
                    new { status = LocalTaskStatus.Finished, releasing = LocalTaskStatus.Releasing, sessionId = result.SessionId, now = Now(), taskId = task.TaskId },
                    tx);
                await outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskResult, task.TaskId, result);
                await StartReplacementAsync(task.TaskId, tx);
            },
            cancellationToken);

    /// <summary>A newer assignment that arrived during the run starts now that the run has ended.</summary>
    private async Task StartReplacementAsync(string taskId, IDbTransaction tx)
    {
        var json = await tx.Connection!.ExecuteScalarAsync<string?>("SELECT replacement FROM local_tasks WHERE task_id = @taskId", new { taskId }, tx);
        if (json is null)
        {
            return;
        }

        var assign = JsonSerializer.Deserialize<AssignTask>(json, ProtocolJson.Options)!;
        await tx.Connection!.ExecuteAsync(
            """
            UPDATE local_tasks
            SET repositories = @repositories, title = @Title, description = @Description, status = @pending, session_id = @ResumeSessionId,
                model = @Model, assignment = @Assignment, next_message = NULL, release_pending = 0, replacement = NULL, updated_at = @now
            WHERE task_id = @taskId
            """,
            new
            {
                taskId,
                repositories = JsonSerializer.Serialize(assign.Repositories, ProtocolJson.Options),
                assign.Title,
                assign.Description,
                assign.ResumeSessionId,
                assign.Model,
                assign.Assignment,
                pending = LocalTaskStatus.Pending,
                now = Now(),
            },
            tx);
    }

    private async Task SetStatusAndReportAsync(LocalTask task, string status, IDbTransaction tx, TaskProgress progress)
    {
        await tx.Connection!.ExecuteAsync(
            "UPDATE local_tasks SET status = @status, updated_at = @now WHERE task_id = @taskId AND status <> @stopping",
            new { status, now = Now(), taskId = task.TaskId, stopping = LocalTaskStatus.Stopping },
            tx);
        await outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskProgress, task.TaskId, progress);
    }

    private async Task ReportProgressAsync(LocalTask task, TaskProgress progress, IDbTransaction tx)
    {
        if (progress.SessionId is not null)
        {
            await tx.Connection!.ExecuteAsync(
                "UPDATE local_tasks SET session_id = @sessionId, updated_at = @now WHERE task_id = @taskId",
                new { sessionId = progress.SessionId, now = Now(), taskId = task.TaskId },
                tx);
        }

        await outbox.EnqueueAsync(tx, Subject(task), MessageTypes.TaskProgress, task.TaskId, progress);
    }

    private async Task InTransactionAsync(Func<IDbTransaction, Task> work, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await work(transaction);
        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
    }

    private const string SelectTasks =
        """
        SELECT task_id AS TaskId, repositories AS Repositories, title AS Title, description AS Description,
               session_id AS SessionId, next_message AS NextMessage, model AS Model, assignment AS Assignment
        FROM local_tasks
        """;

    private string Subject(LocalTask task) => Subjects.TaskEvents(options.Value.Id, task.TaskId);

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    private static string Prompt(LocalTask task) =>
        string.IsNullOrWhiteSpace(task.Description) ? task.Title : $"{task.Title}\n\n{task.Description}";

    private static TaskProgress? ToProgress(LocalTask task, AgentEvent agentEvent) => agentEvent.Type switch
    {
        AgentEvent.SessionStarted => new TaskProgress(task.TaskId, ProgressKind.SessionStarted, SessionId: agentEvent.SessionId, Assignment: task.Assignment),
        AgentEvent.AgentMessage => new TaskProgress(task.TaskId, ProgressKind.AgentMessage, Truncate(agentEvent.Text), Assignment: task.Assignment),
        AgentEvent.ToolUse => new TaskProgress(task.TaskId, ProgressKind.ToolUse, agentEvent.Name, Assignment: task.Assignment),
        _ => null,
    };

    private static TaskUsage? ToUsage(LocalTask task, AgentEvent agentEvent) =>
        agentEvent is { Type: AgentEvent.Usage, MessageId: { } messageId }
            ? new TaskUsage(
                task.TaskId,
                messageId,
                agentEvent.Model,
                agentEvent.InputTokens ?? 0,
                agentEvent.CacheCreationTokens ?? 0,
                agentEvent.CacheReadTokens ?? 0,
                agentEvent.OutputTokens ?? 0,
                task.Assignment)
            : null;

    private static string? ErrorOf(AgentEvent? final) => final switch
    {
        null => "The agent ended without a result.",
        { Type: AgentEvent.Error } => final.Message,
        { Type: AgentEvent.Cancelled } => "The session was cancelled.",

        // What the agent said last says more than the subtype, which is 'success' even for a session that could
        // not start (e.g. "Not logged in"); a session stopped by a limit has no text and is named by its subtype.
        { Text: { } text } when !string.IsNullOrWhiteSpace(text) => Truncate(text.Trim()),
        _ => $"The session ended with '{final.Subtype}'.",
    };

    private static string? Truncate(string? text) =>
        text is { Length: > MaxSummaryLength } ? text[..MaxSummaryLength] : text;
}

/// <summary>A task stored on the worker.</summary>
internal sealed class LocalTask
{
    public string TaskId { get; init; } = "";
    public IReadOnlyList<TaskRepository> Repositories { get; init; } = [];
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string? SessionId { get; init; }

    /// <summary>The message a continued session resumes with, instead of the task's prompt.</summary>
    public string? NextMessage { get; init; }

    /// <summary>The model the master chose for the task; without one the worker's setting applies.</summary>
    public string? Model { get; init; }

    /// <summary>The number of the master's assignment this task is held under, put on every event of it.</summary>
    public int Assignment { get; init; }
}

/// <summary>
/// The turns of the sessions of one run. Tokens are not counted here: each model response is
/// reported as it comes, by a <see cref="TaskUsage"/>.
/// </summary>
internal sealed class TurnCount
{
    public int? Value { get; private set; }

    public void Add(AgentEvent? final)
    {
        if (final?.NumTurns is { } turns)
        {
            Value = (Value ?? 0) + turns;
        }
    }
}

internal sealed class LocalTaskRow
{
    public string TaskId { get; init; } = "";
    public string Repositories { get; init; } = "[]";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string? SessionId { get; init; }
    public string? NextMessage { get; init; }
    public string? Model { get; init; }
    public int Assignment { get; init; }

    public LocalTask ToTask() => new()
    {
        TaskId = TaskId,
        Repositories = JsonSerializer.Deserialize<List<TaskRepository>>(Repositories, ProtocolJson.Options) ?? [],
        Title = Title,
        Description = Description,
        SessionId = SessionId,
        NextMessage = NextMessage,
        Model = Model,
        Assignment = Assignment,
    };
}
