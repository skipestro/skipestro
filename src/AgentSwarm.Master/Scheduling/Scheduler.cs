using System.Globalization;
using System.Text;
using AgentSwarm.Contracts;
using AgentSwarm.Forges;
using AgentSwarm.Master.Forges;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Scheduling;

/// <summary>
/// Gives queued tasks to registered workers that serve every repository of the task, have its agent and the components it
/// needs ready and run no other task. One that is offline gets none, since its command would
/// wait in its queue while another worker could take the task; nor does one that is about to change its version, or that
/// has not done so since the master began to speak another protocol.
/// The status change and the AssignTask command are written in one transaction.
/// </summary>
public sealed class Scheduler(
    SqliteDatabase database,
    Outbox outbox,
    IForgeRegistry forges,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<Scheduler> logger)
{
    /// <summary>Assigns queued tasks to idle workers, one each. Returns the number assigned.</summary>
    public async Task<int> AssignQueuedAsync(CancellationToken cancellationToken)
    {
        // Asked before the transaction, since forge calls never run inside one.
        var authors = await CommitAuthorsAsync(cancellationToken);

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var workers = (await connection.QueryAsync<WorkerRow>(
            """
            SELECT w.id AS Id, w.repositories AS Repositories, w.components AS Components,
                   NOT EXISTS (SELECT 1 FROM tasks t
                               WHERE t.worker_id = w.id AND t.status IN @occupying) AS Idle
            FROM workers w
            WHERE w.last_seen_at >= @onlineSince AND w.protocol_version = @protocol
                  AND NOT EXISTS (SELECT 1 FROM worker_updates u
                                  WHERE u.worker_id = w.id
                                        AND (u.switched = 1 OR (u.state = 'Draining' AND u.error IS NULL)))
            ORDER BY w.registered_at
            """,
            new
            {
                occupying = SwarmTaskStatus.OccupyingWorker,
                protocol = Protocol.Version,
                onlineSince = (timeProvider.GetUtcNow() - options.Value.WorkerOfflineAfter).ToString("O"),
            },
            transaction)).ToList();

        var queued = await connection.QueryAsync<QueuedRow>(
            """
            SELECT id AS Id, repository AS Repository, workspace AS Workspace, title AS Title,
                   description AS Description, pending_message AS PendingMessage, agent AS Agent, model AS Model, requires AS Requires, assignment + 1 AS Assignment
            FROM tasks WHERE status = @queued ORDER BY created_at
            """,
            new { queued = SwarmTaskStatus.Queued },
            transaction);
        var parts = (await connection.QueryAsync<RepositoryRow>(
            """
            SELECT r.task_id AS TaskId, r.repository AS Repository, r.path AS Path, r.base_branch AS BaseBranch, r.branch AS Branch
            FROM task_repositories r JOIN tasks t ON t.id = r.task_id
            WHERE t.status = @queued ORDER BY r.path, r.repository
            """,
            new { queued = SwarmTaskStatus.Queued },
            transaction)).ToLookup(r => r.TaskId);

        var assigned = 0;
        var catalog = options.Value.Repositories;
        foreach (var task in queued)
        {
            var repositories = new List<TaskRepository>();
            foreach (var part in parts[task.Id])
            {
                if (!catalog.TryGetValue(part.Repository, out var entry))
                {
                    logger.LogWarning("Task {TaskId} waits: repository {Repository} is not in the catalog.", task.Id, part.Repository);
                    repositories.Clear();
                    break;
                }

                CommitAuthor? author = null;
                if (forges.Find(part.Repository) is not null && !authors.TryGetValue(part.Repository, out author))
                {
                    logger.LogWarning("Task {TaskId} waits: the forge of repository {Repository} did not say who the master acts as.", task.Id, part.Repository);
                    repositories.Clear();
                    break;
                }

                repositories.Add(new TaskRepository(part.Repository, entry.Url, part.BaseBranch ?? entry.BaseBranch, part.Branch, part.Path, author));
            }

            var agent = task.Agent ?? options.Value.DefaultAgent;
            var names = repositories.Select(r => r.Name).ToList();
            var needed = options.Value.RequiredComponents(task.Workspace, names, TaskRequirements.FromJson(task.Requires));
            var worker = repositories.Count == 0
                ? null
                : workers.FirstOrDefault(w => w.Idle && w.Offer.Runs(agent) && w.Offer.Serves(names) && w.Offer.Lacks(needed).Count == 0);
            if (worker is null)
            {
                continue;
            }

            await connection.ExecuteAsync(
                "UPDATE tasks SET status = @status, worker_id = @workerId, agent = @agent, assignment = @assignment, pending_message = NULL, updated_at = @now WHERE id = @id",
                new
                {
                    status = SwarmTaskStatus.Assigned,
                    workerId = worker.Id,
                    agent,
                    assignment = task.Assignment,
                    now = timeProvider.GetUtcNow().ToString("O"),
                    id = task.Id,
                },
                transaction);
            await outbox.EnqueueAsync(
                transaction,
                Subjects.WorkerCommands(worker.Id),
                MessageTypes.AssignTask,
                task.Id,
                new AssignTask(task.Id, repositories, task.Title, Prompt(task, repositories), Model: task.Model ?? ModelFor(agent, SpansWorkspace(task, repositories)), Assignment: task.Assignment, Agent: agent));
            await TaskEvents.AddAsync(transaction, task.Id, TaskEvents.Assigned, worker.Id, timeProvider.GetUtcNow());

            worker.Idle = false;
            assigned++;
        }

        await transaction.CommitAsync(cancellationToken);
        if (assigned > 0)
        {
            outbox.NotifyEnqueued();
        }

        return assigned;
    }

    /// <summary>
    /// The author of the agent's commits in each repository on a forge: the forge user the master acts
    /// as. A forge that cannot be asked is left out, and tasks on its repositories wait for the next round.
    /// </summary>
    private async Task<Dictionary<string, CommitAuthor>> CommitAuthorsAsync(CancellationToken cancellationToken)
    {
        var authors = new Dictionary<string, CommitAuthor>(StringComparer.Ordinal);
        foreach (var repository in forges.Repositories)
        {
            try
            {
                var user = await repository.Forge.GetUserAsync(cancellationToken);
                authors[repository.Name] = new CommitAuthor(user.Name, user.Email ?? CommitAuthor.Default.Email);
            }
            catch (ForgeException ex)
            {
                logger.LogWarning(ex, "Could not ask the forge of repository {Repository} who the master acts as.", repository.Name);
            }
        }

        return authors;
    }

    /// <summary>
    /// True for a task on a workspace's root that brings members with it. A task on one member also runs in
    /// its workspace, under the root, but changes that member alone.
    /// </summary>
    private static bool SpansWorkspace(QueuedRow task, List<TaskRepository> repositories) =>
        repositories.Count > 1 && repositories[0].Name == task.Repository;

    /// <summary>The model of a task that names none: the workspace model for work across a workspace, else the default. Both are names the default agent knows.</summary>
    private string? ModelFor(string agent, bool spansWorkspace) =>
        agent != options.Value.DefaultAgent ? null : (spansWorkspace ? Setting(options.Value.WorkspaceModel) : null) ?? Setting(options.Value.DefaultModel);

    private static string? Setting(string? model) => string.IsNullOrWhiteSpace(model) ? null : model.Trim();

    /// <summary>
    /// The task's description, followed for a workspace task by what its working copy holds, and by the
    /// message left for its next session: a review whose worker is gone, or a person's note on a retry.
    /// </summary>
    private string Prompt(QueuedRow task, IReadOnlyList<TaskRepository> repositories)
    {
        var prompt = new StringBuilder(task.Description);
        if (task.Workspace is not null)
        {
            prompt.Append("\n\n").Append(WorkspacePrompt(
                task.Workspace,
                repositories,
                TaskTargets.LeftOut(options.Value, task.Workspace, repositories.Select(r => r.Name))));
        }

        if (task.PendingMessage is not null)
        {
            prompt.Append("\n\n").Append(task.PendingMessage);
        }

        return prompt.ToString();
    }

    /// <summary>Tells the agent which repositories are in its working copy and which are not.</summary>
    internal static string WorkspacePrompt(string workspace, IReadOnlyList<TaskRepository> repositories, IReadOnlyList<string> leftOut)
    {
        var text = new StringBuilder("This task runs in the ").Append(workspace).Append(" workspace. ");
        text.Append(CultureInfo.InvariantCulture, $"The top folder of the working copy is the {repositories[0].Name} repository");
        var members = repositories.Skip(1).ToList();
        if (members.Count == 0)
        {
            text.Append(", with none of its members.");
        }
        else
        {
            text.Append("; inside it are these member repositories:");
            foreach (var member in members)
            {
                text.Append(CultureInfo.InvariantCulture, $"\n- `{member.Path}/` ({member.Name})");
            }
        }

        if (leftOut.Count > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n\nNot checked out for this task, so do not build, run or change them: {string.Join(", ", leftOut)}.");
        }

        text.Append("\n\nEach of these is a git repository of its own: commit in the one you changed, by its own conventions.");
        return text.ToString();
    }

    private sealed class WorkerRow
    {
        public string Id { get; init; } = "";

        public string Repositories { get; init; } = "[]";

        public string Components { get; init; } = "[]";

        public bool Idle { get; set; }

        public WorkerOffer Offer => field ??= new WorkerOffer(Repositories, Components);
    }

    private sealed class QueuedRow
    {
        public string Id { get; init; } = "";
        public string Repository { get; init; } = "";
        public string? Workspace { get; init; }
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";

        /// <summary>Review feedback for a task whose earlier worker is gone, to put in the new session's prompt.</summary>
        public string? PendingMessage { get; init; }

        /// <summary>The agent the task asks for or ran on; null for the default one.</summary>
        public string? Agent { get; init; }

        public string? Model { get; init; }

        public string? Requires { get; init; }

        /// <summary>The number of the assignment about to be made: one more than the task's last.</summary>
        public int Assignment { get; init; }
    }

    private sealed class RepositoryRow
    {
        public string TaskId { get; init; } = "";
        public string Repository { get; init; } = "";
        public string Path { get; init; } = "";
        public string? BaseBranch { get; init; }
        public string Branch { get; init; } = "";
    }
}

/// <summary>Runs the <see cref="Scheduler"/> periodically.</summary>
public sealed class SchedulerService(
    Scheduler scheduler,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<SchedulerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.SchedulerInterval, timeProvider);
        do
        {
            try
            {
                var assigned = await scheduler.AssignQueuedAsync(stoppingToken);
                if (assigned > 0)
                {
                    logger.LogInformation("Assigned {Count} task(s).", assigned);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Scheduling failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
