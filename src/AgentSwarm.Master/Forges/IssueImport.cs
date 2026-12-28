using System.Globalization;
using AgentSwarm.Forges;
using AgentSwarm.Master.Catalog;
using AgentSwarm.Master.Tasks;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// The body of POST /tasks/import: an issue by its web address, or by its number and the catalog repository it is in. With an address the
/// repository is needed only if several of the catalog are that project.
/// </summary>
public sealed record ImportIssueRequest(string? Issue, string? Repository = null);

/// <summary>What became of a request for an issue: its task, made just now or there before, or why there is none.</summary>
public sealed record ImportedIssue(string? TaskId, bool Created = false, string? Error = null);

/// <summary>Makes drafts of issues, whose labels say what they are on, which model they want and what they need.</summary>
public sealed class IssueImport(IForgeRegistry forges, TaskDrafts drafts, ICatalog catalog, IOptions<MasterOptions> options, ILogger<IssueImport> logger)
{
    /// <summary>
    /// Makes a draft of one open issue, whatever its labels, also if a task of it was deleted before. An issue that has a task keeps it.
    /// </summary>
    public async Task<ImportedIssue> ImportAsync(ImportIssueRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (repository, number, error) = Find(request.Issue?.Trim() ?? "", request.Repository?.Trim() ?? "");
        if (repository is null)
        {
            return new ImportedIssue(null, Error: error);
        }

        if (await drafts.FindTaskAsync(repository.Name, number, cancellationToken) is { } known)
        {
            return new ImportedIssue(known);
        }

        SourceIssue? issue;
        try
        {
            issue = await repository.Issues.GetIssueAsync(repository.Project, number, cancellationToken);
        }
        catch (ForgeException ex)
        {
            return new ImportedIssue(null, Error: $"The forge failed. {ex.Message}");
        }

        if (issue is not { Open: true })
        {
            return new ImportedIssue(null, Error: issue is null ? $"'{repository.Name}' has no issue {number}." : $"Issue {number} of '{repository.Name}' is closed.");
        }

        await drafts.RecallIssueAsync(repository.Name, number, cancellationToken);
        await TrackAsync(repository.Name, issue, create: true, cancellationToken);
        return await drafts.FindTaskAsync(repository.Name, number, cancellationToken) is { } made
            ? new ImportedIssue(made, Created: true)
            : new ImportedIssue(null, Error: $"Issue {number} of '{repository.Name}' was closed or its draft deleted meanwhile.");
    }

    /// <summary>Keeps the draft of an issue as it reads now; see <see cref="TaskDrafts.TrackIssueAsync"/>.</summary>
    internal Task TrackAsync(string repository, SourceIssue issue, bool create, CancellationToken cancellationToken) =>
        drafts.TrackIssueAsync(repository, issue, TargetOf(repository, issue), ModelOf(issue), RequirementsOf(issue), create, cancellationToken);

    private (ForgeRepository? Repository, long Number, string? Error) Find(string issue, string name)
    {
        var named = name.Length == 0 ? null : forges.Find(name);
        if (name.Length > 0 && named is null)
        {
            return (null, 0, $"The catalog has no repository '{name}' on a forge.");
        }

        if (long.TryParse(issue.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return named is null ? (null, 0, "A number needs the repository the issue is in.") : (named, number, null);
        }

        var found = (named is null ? forges.Repositories : [named])
            .Select(r => (Repository: r, Address: r.Issues.FindAddress(issue)))
            .Where(f => f.Address is not null && string.Equals(f.Address.Project, f.Repository.Project, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return found switch
        {
            [var one] => (one.Repository, one.Address!.Number, null),
            [] => (null, 0, $"'{issue}' is neither a number nor the address of an issue in {(named is null ? "a repository of the catalog" : $"'{name}'")}."),
            _ => (null, 0, $"Several repositories of the catalog are that project, so name one: {string.Join(", ", found.Select(f => f.Repository.Name).Order(StringComparer.Ordinal))}."),
        };
    }

    /// <summary>
    /// The model an issue asks for through a model label, or null for the default. Of several, the
    /// first by name wins.
    /// </summary>
    private string? ModelOf(SourceIssue issue)
    {
        var prefix = options.Value.ModelLabelPrefix;
        var models = issue.Labels
            .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal) && l.Length > prefix.Length)
            .Select(l => l[prefix.Length..].Trim())
            .Order(StringComparer.Ordinal)
            .ToList();
        if (models.Count > 1)
        {
            logger.LogWarning("Issue {Url} names several models; it runs on {Model}.", issue.Url, models[0]);
        }

        return models.FirstOrDefault();
    }

    /// <summary>
    /// The components an issue asks for through its requirement labels. One that no component can be called is kept: its task waits and
    /// says for what, where without it the task would run on a worker that does not suit it.
    /// </summary>
    private IReadOnlyList<string> RequirementsOf(SourceIssue issue)
    {
        var prefix = options.Value.RequirementLabelPrefix;
        return TaskRequirements.Of(issue.Labels
            .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => l[prefix.Length..]));
    }

    /// <summary>
    /// What an issue's labels put its task on: the repository or the workspace they name, else the issue's own
    /// repository. Nothing is guessed: with a label that names what is not there the task would do its work in the wrong place.
    /// </summary>
    private IssueTarget TargetOf(string repository, SourceIssue issue)
    {
        var repositories = Named(options.Value.RepositoryLabelPrefix);
        var workspaces = Named(options.Value.WorkspaceLabelPrefix);
        switch (repositories.Count + workspaces.Count)
        {
            case 0:
                return new IssueTarget(repository);
            case > 1:
                var labels = repositories.Select(r => options.Value.RepositoryLabelPrefix + r).Concat(workspaces.Select(w => options.Value.WorkspaceLabelPrefix + w));
                return new IssueTarget(repository, Error: $"Its labels name more than one repository or workspace, of which a task has one: {string.Join(", ", labels)}.");
        }

        var (target, errors) = TaskTargets.Resolve(catalog.Current, repositories.FirstOrDefault(), workspaces.FirstOrDefault());
        var error = target is null
            ? string.Join(' ', errors)
            : target.Workspace is null ? null : TaskTargets.IssueError(catalog.Current, target.Workspace, repository);
        return error is null ? new IssueTarget(target!.Top, target.Workspace) : new IssueTarget(repository, Error: error);

        List<string> Named(string prefix) =>
            [.. issue.Labels
                .Where(l => prefix.Length > 0 && l.StartsWith(prefix, StringComparison.Ordinal))
                .Select(l => l[prefix.Length..].Trim())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)];
    }
}
