using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tasks;

/// <summary>A created task, or what is wrong with the request, by field.</summary>
public sealed record TaskCreationResult(TaskView? Task, IDictionary<string, string[]> Errors);

/// <summary>
/// Checks a request for a hand-written task against the catalog and queues it, or keeps it as a draft; the HTTP API and the MCP tools
/// both create tasks here.
/// </summary>
public sealed class TaskCreation(TaskStore store, IOptions<MasterOptions> options)
{
    public async Task<TaskCreationResult> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        TaskTarget? target = null;
        var id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(request.Repository))
        {
            errors["repository"] = ["Required."];
        }
        else
        {
            var resolved = TaskTargets.Resolve(options.Value, request.Repository.Trim(), request.Members, request.BaseBranches, request.Branches);
            target = resolved.Target;
            if (resolved.Errors.Count > 0)
            {
                errors["repository"] = [.. resolved.Errors];
            }
            else if (!request.Draft && !string.IsNullOrWhiteSpace(request.Title) &&
                await store.BranchErrorsAsync(id, target!, request.Title.Trim(), cancellationToken) is { Count: > 0 } unnamed)
            {
                errors["branches"] = [.. unnamed];
            }
        }

        if (string.IsNullOrWhiteSpace(request.Title))
        {
            errors["title"] = ["Required."];
        }

        if (request.Draft && (request.BaseBranches is { Count: > 0 } || request.Branches is { Count: > 0 }))
        {
            errors["draft"] = ["A draft takes its branches when it is queued."];
        }

        if (errors.Count > 0)
        {
            return new TaskCreationResult(null, errors);
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        var (repository, title, description) = (request.Repository.Trim(), request.Title.Trim(), request.Description ?? "");
        var task = request.Draft
            ? await store.CreateDraftAsync(repository, title, description, request.Members, model, cancellationToken)
            : await store.CreateAsync(repository, title, description, cancellationToken, target, model, id);
        return new TaskCreationResult(task, errors);
    }
}
