using System.Text.Json;
using AgentSwarm.Master.Forges;
using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// What a draft is queued with; what is left out stays as the draft has it. The optional request body of
/// POST /tasks/{id}/queue.
/// </summary>
public sealed record QueueDraftRequest(
    string? Title = null,
    string? Description = null,
    IReadOnlyList<string>? Members = null,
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
/// Tasks not ready for an agent yet: written by hand, or following an open issue nobody is assigned to. No worker
/// gets a draft; its working copy and branches are worked out when it is queued, with the spec it is given then.
/// </summary>
/// <remarks>
/// Queuing the draft of an issue assigns the issue to the master's user, which is also what makes the issue's import
/// queue a draft as it stands. The gate keeps the two apart, so that an import that sees the new assignee first
/// cannot queue the draft without its spec.
/// </remarks>
public sealed class TaskDrafts(SqliteDatabase database, IForgeRegistry forges, IOptions<MasterOptions> options, TimeProvider timeProvider) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Keeps a draft for an issue nobody is assigned to, as the issue reads now; an issue that has another task is left to it.</summary>
    internal async Task TrackIssueAsync(string repository, SourceIssue issue, string? model, IReadOnlyList<string> members, IReadOnlyList<string> requires, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO tasks (id, repository, title, description, status, model, draft_members, requires, issue_number, issue_url, created_at, updated_at)
            VALUES (@id, @repository, @Title, @description, @draft, @model, @members, @requires, @Number, @Url, @now, @now)
            ON CONFLICT (repository, issue_number) WHERE issue_number IS NOT NULL DO UPDATE SET
                title = excluded.title, description = excluded.description, model = excluded.model,
                draft_members = excluded.draft_members, requires = excluded.requires, updated_at = excluded.updated_at
            WHERE status = @draft AND (title <> excluded.title OR description <> excluded.description
                OR model IS NOT excluded.model OR draft_members IS NOT excluded.draft_members
                OR requires IS NOT excluded.requires)
            """,
            new
            {
                id = Guid.NewGuid().ToString("N"),
                repository,
                issue.Title,
                description = DescriptionOf(issue.Body, issue.Url),
                draft = SwarmTaskStatus.Draft,
                model,
                members = MembersJson(members),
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
            "SELECT id FROM tasks WHERE repository = @repository AND issue_number = @issue AND status = @draft",
            new { repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>The issues of a repository that have drafts.</summary>
    internal async Task<IReadOnlyList<long>> IssuesAsync(string repository, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return (await connection.QueryAsync<long>(
            "SELECT issue_number FROM tasks WHERE repository = @repository AND issue_number IS NOT NULL AND status = @draft",
            new { repository, draft = SwarmTaskStatus.Draft })).ToList();
    }

    /// <summary>Drops the draft of an issue that is no longer open and free.</summary>
    internal async Task DropIssueAsync(string repository, long issue, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "DELETE FROM tasks WHERE repository = @repository AND issue_number = @issue AND status = @draft",
            new { repository, issue, draft = SwarmTaskStatus.Draft });
    }

    /// <summary>
    /// Queues a draft for an agent, with what <paramref name="request"/> gives in place of what the draft says. The
    /// issue of one that has an issue is assigned to the master's user first, unless someone else took it. A branch
    /// its template cannot name is refused, unless <paramref name="nameAnyway"/> says that nobody can give it a name.
    /// </summary>
    public async Task<QueueDraftResult> QueueAsync(string id, QueueDraftRequest? request, CancellationToken cancellationToken, bool nameAnyway = false)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await QueueAloneAsync(id, request ?? new QueueDraftRequest(), nameAnyway, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            return QueueDraftResult.Refused("issue", $"The forge failed; the task is still a draft. {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<QueueDraftResult> QueueAloneAsync(string id, QueueDraftRequest request, bool nameAnyway, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var draft = await connection.QuerySingleOrDefaultAsync<DraftRow>(
            """
            SELECT repository AS Repository, title AS Title, description AS Description, status AS Status, agent AS Agent, model AS Model,
                   draft_members AS Members, requires AS Requires, issue_number AS IssueNumber, issue_url AS IssueUrl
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

        var members = request.Members ?? (draft.Members is null ? null : JsonSerializer.Deserialize<List<string>>(draft.Members));
        var (target, errors) = TaskTargets.Resolve(options.Value, draft.Repository, members, request.BaseBranches, request.Branches);
        if (target is null)
        {
            return QueueDraftResult.Refused("repository", [.. errors]);
        }

        // Before the issue is taken: the import would queue the draft of a taken issue without the spec given here.
        var title = Given(request.Title) ?? draft.Title;
        if ((await TaskStore.NameBranchesAsync(connection, null, id, target, options.Value, title, draft.IssueNumber, nameAnyway)).Errors is { Count: > 0 } unnamed)
        {
            return QueueDraftResult.Refused("branches", [.. unnamed]);
        }

        if (draft.IssueNumber is { } issue && await TakeIssueAsync(draft.Repository, issue, cancellationToken) is { } refusal)
        {
            return QueueDraftResult.Refused("issue", refusal);
        }

        var at = timeProvider.GetUtcNow();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var (named, taken) = await TaskStore.NameBranchesAsync(connection, transaction, id, target, options.Value, title, draft.IssueNumber, nameAnyway);
        if (taken.Count > 0)
        {
            return QueueDraftResult.Refused("branches", [.. taken]);
        }

        var queued = await connection.ExecuteAsync(
            """
            UPDATE tasks SET status = @queued, title = @title, description = @description, agent = @agent, model = @model, workspace = @workspace,
                             requires = @requires, draft_members = NULL, updated_at = @now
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
                workspace = target.Workspace,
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

    /// <summary>The members a draft names, as the database keeps them; null for the workspace's defaults.</summary>
    internal static string? MembersJson(IReadOnlyList<string>? members) =>
        members is { Count: > 0 } ? JsonSerializer.Serialize(members) : null;

    private static string? Given(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private string Now() => timeProvider.GetUtcNow().ToString("O");

    public void Dispose() => _gate.Dispose();

    private sealed class DraftRow
    {
        public string Repository { get; init; } = "";
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";
        public string Status { get; init; } = "";
        public string? Agent { get; init; }
        public string? Model { get; init; }
        public string? Members { get; init; }
        public string? Requires { get; init; }
        public long? IssueNumber { get; init; }
        public string? IssueUrl { get; init; }
    }
}
