using Dapper;
using Microsoft.Extensions.Options;
using Skipestro.Forges;
using Skipestro.Master.Catalog;
using Skipestro.Master.Forges;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Tasks;

/// <summary>
/// What a draft is queued with; what is left out stays as the draft has it. A repository or a workspace replaces what the
/// draft is on. The draft of an issue needs a title and a description. The request body of POST /tasks/{id}/queue, optional for any other.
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
/// Tasks not ready for an agent yet: written by hand, or following an open issue. No worker
/// gets a draft; its working copy and branches are worked out when it is queued, with the spec it is given then.
/// </summary>
public sealed class TaskDrafts(SqliteDatabase database, IForgeRegistry forges, ICatalog catalog, IOptions<MasterOptions> options, TimeProvider timeProvider)
{
    /// <summary>
    /// Keeps a draft for an issue as it reads now; an issue that has another task is left to it, and so is one without a draft unless
    /// <paramref name="create"/>, or whose task was deleted. One whose labels pick no
    /// target is on the issue's own repository, and the draft's error says why it cannot be queued like that.
    /// </summary>
    internal async Task TrackIssueAsync(string issueRepository, SourceIssue issue, IssueTarget target, string? model, IReadOnlyList<string> requires, bool create, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO tasks (id, repository, workspace, title, description, status, model, requires, error, issue_repository, issue_number, issue_url, created_at, updated_at)
            SELECT @id, @Repository, @Workspace, @Title, @description, @draft, @model, @requires, @Error, @issueRepository, @Number, @Url, @now, @now
            WHERE EXISTS (SELECT 1 FROM tasks WHERE issue_repository = @issueRepository AND issue_number = @Number)
                OR (@create AND NOT EXISTS (SELECT 1 FROM dismissed_issues WHERE repository = @issueRepository AND number = @Number))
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
                create,
                now = Now(),
            });
    }

    /// <summary>The task of an issue, whatever its state, or null if it has none.</summary>
    internal async Task<string?> FindTaskAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<string>(
            "SELECT id FROM tasks WHERE issue_repository = @repository AND issue_number = @issue",
            new { repository, issue });
    }

    /// <summary>Lets an issue whose task was deleted have one again.</summary>
    internal async Task RecallIssueAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync("DELETE FROM dismissed_issues WHERE repository = @repository AND number = @issue", new { repository, issue });
    }

    /// <summary>The issues of a repository that have drafts.</summary>
    internal async Task<IReadOnlyList<long>> IssuesAsync(string repository, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return (await connection.QueryAsync<long>(
            "SELECT issue_number FROM tasks WHERE issue_repository = @repository AND issue_number IS NOT NULL AND status = @draft",
            new { repository, draft = SwarmTaskStatus.Draft })).ToList();
    }

    /// <summary>Drops the draft of an issue that is no longer open.</summary>
    internal async Task DropIssueAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "DELETE FROM tasks WHERE issue_repository = @repository AND issue_number = @issue AND status = @draft",
            new { repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>
    /// Queues a draft for an agent, with what <paramref name="request"/> gives in place of what the draft says. The
    /// issue of one that has an issue must still be open, and its title and description be given: the draft's own are the
    /// issue's, which its author can change until the very moment the draft is queued, after whoever queues it has read them.
    /// </summary>
    public async Task<QueueDraftResult> QueueAsync(string id, QueueDraftRequest? request, CancellationToken cancellationToken)
    {
        request ??= new QueueDraftRequest();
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

        if (draft.IssueNumber is not null)
        {
            string[] error = ["Required for the draft of an issue, whose own text may have changed since it was read."];
            var missing = new Dictionary<string, string[]>();
            if (Given(request.Title) is null)
            {
                missing["title"] = error;
            }

            if (Given(request.Description) is null)
            {
                missing["description"] = error;
            }

            if (missing.Count > 0)
            {
                return new QueueDraftResult(ControlOutcome.Refused, missing);
            }
        }

        if (draft.IssueNumber is { } issue && await IssueErrorAsync(draft.IssueRepository!, issue, cancellationToken) is { } refusal)
        {
            return QueueDraftResult.Refused("issue", refusal);
        }

        var title = Given(request.Title) ?? draft.Title;
        var templates = new BranchTemplates(catalog.Current, options.Value.BranchTemplate);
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
                             workspace = @Workspace, requires = @requires, error = NULL, updated_at = @now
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

    /// <summary>Why the issue cannot be worked on, or null if it can.</summary>
    private async Task<string?> IssueErrorAsync(string repository, long number, CancellationToken cancellationToken)
    {
        if (forges.Find(repository) is not { } onForge)
        {
            return "Its repository is on no forge any more.";
        }

        try
        {
            return await onForge.Issues.GetIssueAsync(onForge.Project, number, cancellationToken) switch
            {
                null => "Its issue was deleted.",
                { Open: false } => "Its issue was closed.",
                _ => null,
            };
        }
        catch (ForgeException ex)
        {
            return $"The forge failed; the task is still a draft. {ex.Message}";
        }
    }

    /// <summary>What a task from an issue says: the text, and where the issue is.</summary>
    internal static string DescriptionOf(string text, string? issueUrl) =>
        issueUrl is null || text.Contains(issueUrl, StringComparison.Ordinal) ? text.Trim() : $"{text.Trim()}\n\nIssue: {issueUrl}".Trim();

    private static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private string Now() => timeProvider.GetUtcNow().ToString("O");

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
