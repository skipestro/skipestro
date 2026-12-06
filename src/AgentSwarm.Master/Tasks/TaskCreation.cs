using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tasks;

/// <summary>A created task, or what is wrong with the request, by field.</summary>
public sealed record TaskCreationResult(TaskView? Task, IDictionary<string, string[]> Errors);

/// <summary>
/// Checks a request for a hand-written task against the catalog and queues it; the HTTP API and the MCP tools
/// both create tasks here.
/// </summary>
public sealed class TaskCreation(TaskStore store, IOptions<MasterOptions> options)
{
    public async Task<TaskCreationResult> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        TaskTarget? target = null;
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
            else if (await store.TakenBranchesAsync(target!, cancellationToken) is { Count: > 0 } taken)
            {
                errors["branches"] = [.. taken];
            }
        }

        if (string.IsNullOrWhiteSpace(request.Title))
        {
            errors["title"] = ["Required."];
        }

        if (errors.Count > 0)
        {
            return new TaskCreationResult(null, errors);
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        var task = await store.CreateAsync(request.Repository.Trim(), request.Title.Trim(), request.Description ?? "", cancellationToken, target, model);
        return new TaskCreationResult(task, errors);
    }
}
