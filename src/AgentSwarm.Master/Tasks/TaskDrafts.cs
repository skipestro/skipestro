using AgentSwarm.Forges;
using AgentSwarm.Master.Catalog;
using AgentSwarm.Master.Forges;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// What a draft is queued with; what is left out stays as the draft has it. A repository or a workspace replaces what the
/// draft is on. The optional request body of POST /tasks/{id}/queue.
/// </summary>
public sealed record QueueDraftRequest(
    string? Title = null,
    string? Description = null,
    string? Repository = null,
    string? Workspace = null,
    IReadOnlyDictionary<string, string>? BaseBranches = null,
    string? Model = null,
    IReadOnlyDictionary<string, string>? Branches = null,
    string? Agent = null,
    IReadOnlyList<string>? Requires = null);

/// <summary>What became of a request to queue a draft; a refused one says what is wrong, by field.</summary>
public sealed record QueueDraftResult(ControlOutcome Outcome, IDictionary<string, string[]> Errors)
{
    internal static QueueDraftResult Of(ControlOutcome outcome) => new(outcome, new Dictionary<string, string[]>());

    internal static QueueDraftResult Refused(string field, params string[] errors) =>
        new(ControlOutcome.Refused, new Dictionary<string, string[]> { [field] = errors });
}

/// <summary>
/// What an issue's labels put its task on: a workspace, with the root as the repository, or a repository alone; or why they do not
/// tell, with the issue's own repository.
/// </summary>
internal sealed record IssueTarget(string Repository, string? Workspace = null, string? Error = null);

/// <summary>
/// Tasks not ready for an agent yet: written by hand, or following an open issue nobody is assigned to. No worker
/// gets a draft; its working copy and branches are worked out when it is queued, with the spec it is given then.
/// </summary>
/// <remarks>
/// Queuing the draft of an issue assigns the issue to the master's user, which is also what makes the issue's import
/// queue a draft as it stands. The gate keeps the two apart, so that an import that sees the new assignee first
/// cannot queue the draft without its spec.
/// </remarks>
public sealed class TaskDrafts(SqliteDatabase database, IForgeRegistry forges, ICatalog catalog, IOptions<MasterOptions> options, TimeProvider timeProvider) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Keeps a draft for an issue as it reads now; an issue that has another task is left to it. One whose labels pick no
    /// target is on the issue's own repository, and the draft's error says why it cannot be queued like that.
    /// </summary>
    internal async Task TrackIssueAsync(string issueRepository, SourceIssue issue, IssueTarget target, string? model, IReadOnlyList<string> requires, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO tasks (id, repository, workspace, title, description, status, model, requires, error, issue_repository, issue_number, issue_url, created_at, updated_at)
            VALUES (@id, @Repository, @Workspace, @Title, @description, @draft, @model, @requires, @Error, @issueRepository, @Number, @Url, @now, @now)
            ON CONFLICT (issue_repository, issue_number) WHERE issue_number IS NOT NULL DO UPDATE SET
                repository = excluded.repository, workspace = excluded.workspace, title = excluded.title, description = excluded.description,
                model = excluded.model, requires = excluded.requires, error = excluded.error, updated_at = excluded.updated_at
            WHERE status = @draft AND (title <> excluded.title OR description <> excluded.description
                OR repository <> excluded.repository OR workspace IS NOT excluded.workspace OR error IS NOT excluded.error
                OR model IS NOT excluded.model OR requires IS NOT excluded.requires)
            """,
            new
            {
                id = Guid.NewGuid().ToString("N"),
                issueRepository,
                target.Repository,
                target.Workspace,
                target.Error,
                issue.Title,
                description = DescriptionOf(issue.Body, issue.Url),
                draft = SwarmTaskStatus.Draft,
                model,
                requires = TaskRequirements.ToJson(requires),
                issue.Number,
                issue.Url,
                now = Now(),
            });
    }

    /// <summary>The draft of an issue, or null if it has none.</summary>
    internal async Task<string?> FindForIssueAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<string>(
            "SELECT id FROM tasks WHERE issue_repository = @repository AND issue_number = @issue AND status = @draft",
            new { repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>Why the labels of an issue pick no target for its draft, unless the issue was told that already.</summary>
    internal async Task<string?> UntoldErrorAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<string>(
            """
            SELECT error FROM tasks
            WHERE issue_repository = @repository AND issue_number = @issue AND status = @draft AND error IS NOT issue_reported
            """,
            new { repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>Notes that the issue of a draft was told of an error.</summary>
    internal async Task ErrorToldAsync(string repository, long issue, string error, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE tasks SET issue_reported = @error WHERE issue_repository = @repository AND issue_number = @issue AND status = @draft",
            new { error, repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>The issues of a repository that have drafts.</summary>
    internal async Task<IReadOnlyList<long>> IssuesAsync(string repository, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return (await connection.QueryAsync<long>(
            "SELECT issue_number FROM tasks WHERE issue_repository = @repository AND issue_number IS NOT NULL AND status = @draft",
            new { repository, draft = SwarmTaskStatus.Draft })).ToList();
    }

    /// <summary>Drops the draft of an issue that is no longer open and free.</summary>
    internal async Task DropIssueAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "DELETE FROM tasks WHERE issue_repository = @repository AND issue_number = @issue AND status = @draft",
            new { repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>
    /// Queues a draft for an agent, with what <paramref name="request"/> gives in place of what the draft says. The
    /// issue of one that has an issue is assigned to the master's user first, unless someone else took it.
    /// </summary>
    public async Task<QueueDraftResult> QueueAsync(string id, QueueDraftRequest? request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await QueueAloneAsync(id, request ?? new QueueDraftRequest(), cancellationToken);
        }
        catch (ForgeException ex)
        {
            return QueueDraftResult.Refused("issue", $"The forge failed; the task is still a draft. {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<QueueDraftResult> QueueAloneAsync(string id, QueueDraftRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var draft = await connection.QuerySingleOrDefaultAsync<DraftRow>(
            """
            SELECT repository AS Repository, workspace AS Workspace, title AS Title, description AS Description, status AS Status, agent AS Agent,
                   model AS Model, requires AS Requires, error AS Error, issue_repository AS IssueRepository, issue_number AS IssueNumber, issue_url AS IssueUrl
            FROM tasks WHERE id = @id
            """,
            new { id });
        if (draft?.Status != SwarmTaskStatus.Draft)
        {
            return QueueDraftResult.Of(draft is null ? ControlOutcome.NotFound : ControlOutcome.WrongState);
        }

        if (AgentName.Error(request.Agent) is { } unusable)
        {
            return QueueDraftResult.Refused("agent", unusable);
        }

        if (TaskRequirements.Error(request.Requires) is { } misnamed)
        {
            return QueueDraftResult.Refused("requires", misnamed);
        }

        var given = Given(request.Repository) is not null || Given(request.Workspace) is not null;
        if (!given && draft.Error is { } unclear)
        {
            return QueueDraftResult.Refused("issue", unclear);
        }

        var (repository, workspace) = given
            ? (request.Repository, request.Workspace)
            : (draft.Workspace is null ? draft.Repository : null, draft.Workspace);
        var (target, errors) = TaskTargets.Resolve(catalog.Current, repository, workspace, request.BaseBranches, request.Branches);
        if (target is null)
        {
            return QueueDraftResult.Refused(workspace is null ? "repository" : "workspace", [.. errors]);
        }

        if (target.Workspace is not null && draft.IssueRepository is not null
            && TaskTargets.IssueError(catalog.Current, target.Workspace, draft.IssueRepository) is { } elsewhere)
        {
            return QueueDraftResult.Refused("workspace", elsewhere);
        }

        // Before the issue is taken: the import would queue the draft of a taken issue without the spec given here.
        var title = Given(request.Title) ?? draft.Title;
        var templates = new BranchTemplates(catalog.Current, options.Value.BranchTemplate);
        if ((await TaskStore.NameBranchesAsync(connection, null, id, target, templates, title, draft.IssueNumber)).Errors is { Count: > 0 } unnamed)
        {
            return QueueDraftResult.Refused("branches", [.. unnamed]);
        }

        if (draft.IssueNumber is { } issue && await TakeIssueAsync(draft.IssueRepository!, issue, cancellationToken) is { } refusal)
        {
            return QueueDraftResult.Refused("issue", refusal);
        }

        var at = timeProvider.GetUtcNow();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var (named, taken) = await TaskStore.NameBranchesAsync(connection, transaction, id, target, templates, title, draft.IssueNumber);
        if (taken.Count > 0)
        {
            return QueueDraftResult.Refused("branches", [.. taken]);
        }

        var queued = await connection.ExecuteAsync(
            """
            UPDATE tasks SET status = @queued, title = @title, description = @description, agent = @agent, model = @model, repository = @Top,
                             workspace = @Workspace, requires = @requires, error = NULL, issue_reported = NULL, updated_at = @now
            WHERE id = @id AND status = @draft
            """,
            new
            {
                queued = SwarmTaskStatus.Queued,
                draft = SwarmTaskStatus.Draft,
                title,
                description = Given(request.Description) is { } spec ? DescriptionOf(spec, draft.IssueUrl) : draft.Description,
                agent = AgentName.Given(request.Agent) ?? draft.Agent,
                model = Given(request.Model) ?? draft.Model,
                target.Top,
                target.Workspace,
                requires = request.Requires is null ? draft.Requires : TaskRequirements.ToJson(request.Requires),
                now = at.ToString("O"),
                id,
            },
            transaction);
        if (queued == 0)
        {
            return QueueDraftResult.Of(ControlOutcome.WrongState);
        }

        await TaskEvents.AddAsync(transaction, id, TaskEvents.DraftQueued, null, at);
        await TaskStore.AddRepositoriesAsync(transaction, id, named, at);
        await transaction.CommitAsync(cancellationToken);
        return QueueDraftResult.Of(ControlOutcome.Done);
    }

    /// <summary>Assigns the issue to the master's user; the reason if it cannot be worked on.</summary>
    private async Task<string?> TakeIssueAsync(string repository, long number, CancellationToken cancellationToken)
    {
        if (forges.Find(repository) is not { } onForge)
        {
            return "Its repository is on no forge any more.";
        }

        switch (await onForge.Issues.GetIssueAsync(onForge.Project, number, cancellationToken))
        {
            case null:
                return "Its issue was deleted.";
            case { Open: false }:
                return "Its issue was closed.";
            case { Assignee: IssueAssignee.SomeoneElse }:
                return "Its issue is assigned to someone else.";
            case { Assignee: IssueAssignee.Nobody }:
                await onForge.Issues.AssignAsync(onForge.Project, number, cancellationToken);
                break;
        }

        return null;
    }

    /// <summary>What a task from an issue says: the text, and where the issue is.</summary>
    internal static string DescriptionOf(string text, string? issueUrl) =>
        issueUrl is null || text.Contains(issueUrl, StringComparison.Ordinal) ? text.Trim() : $"{text.Trim()}\n\nIssue: {issueUrl}".Trim();

    private static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    public void Dispose() => _gate.Dispose();

    private sealed class DraftRow
    {
        public string Repository { get; init; } = "";
        public string? Workspace { get; init; }
        public string? Error { get; init; }
        public string? IssueRepository { get; init; }
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";
        public string Status { get; init; } = "";
        public string? Agent { get; init; }
        public string? Model { get; init; }
        public string? Requires { get; init; }
        public long? IssueNumber { get; init; }
        public string? IssueUrl { get; init; }
    }
}
