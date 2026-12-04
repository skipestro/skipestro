using AgentSwarm.Master.Components;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Forges;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master;

/// <summary>
/// Request body of POST /tasks. A task on a repository of a workspace runs in that workspace, with
/// the members named here (or its defaults) and, per repository, a base branch other than the catalog's.
/// </summary>
public sealed record CreateTaskRequest(
    string Repository,
    string Title,
    string Description,
    IReadOnlyList<string>? Members = null,
    IReadOnlyDictionary<string, string>? BaseBranches = null);

/// <summary>A task with its working copy, its pushed changes and its events, as GET /tasks/{id} returns it.</summary>
public sealed record TaskDetails(
    TaskView Task,
    IReadOnlyList<TaskRepositoryView> Repositories,
    IReadOnlyList<TaskChangeView> Changes,
    IReadOnlyList<TaskEventView> Events);

/// <summary>Builds the master's web application: the HTTP API and the web UI.</summary>
public static class MasterApp
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        // The application name picks the static assets manifest; pinned so that a host started from
        // another assembly, such as a test, still finds the master's web UI assets.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(MasterApp).Assembly.GetName().Name,
        });
        configure?.Invoke(builder);

        var section = builder.Configuration.GetSection(MasterOptions.Section);
        builder.Services.AddOptions<MasterOptions>().Bind(section).ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<MasterOptions>, CatalogValidator>();
        var options = section.Get<MasterOptions>() ?? new MasterOptions();

        builder.Services.AddSwarmMessaging(options.NodeId, options.DatabasePath, options.NatsUrl, MasterSchema.Migrations);
        builder.Services.AddSingleton<TaskStore>();
        builder.Services.AddSingleton<Scheduler>();
        builder.Services.AddSingleton<WorkerEventApplier>();
        builder.Services.AddSingleton<WorkerRegistry>();
        builder.Services.AddHostedService<MasterMessagingService>();
        builder.Services.AddHostedService<SchedulerService>();
        builder.Services.AddSingleton<IForgeRegistry, ForgeRegistry>();
        builder.Services.AddSingleton<ForgeSynchronizer>();
        builder.Services.AddHostedService<ForgeSyncService>();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();

        var app = builder.Build();
        app.UseAntiforgery();
        app.MapStaticAssets();
        // The pages live under /ui so that they never shadow an API route.
        app.MapGet("/", () => Results.Redirect("/ui")).ExcludeFromDescription();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        MapTaskApi(app);
        MapWorkerApi(app);
        return app;
    }

    private static void MapWorkerApi(WebApplication app)
    {
        var workers = app.MapGroup("/workers");
        workers.MapGet("/", (WorkerRegistry registry, CancellationToken ct) => registry.ListAsync(ct));

        // Takes a worker out of the swarm for good; its tasks move to other workers.
        workers.MapDelete("/{id}", async (string id, WorkerRegistry registry, CancellationToken ct) =>
            await registry.RemoveAsync(id, ct) ? Results.NoContent() : Results.NotFound());
    }

    private static void MapTaskApi(WebApplication app)
    {
        var tasks = app.MapGroup("/tasks");

        tasks.MapPost("/", async (CreateTaskRequest request, TaskStore store, IOptions<MasterOptions> options, CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>();
            TaskTarget? target = null;
            if (string.IsNullOrWhiteSpace(request.Repository))
            {
                errors["repository"] = ["Required."];
            }
            else
            {
                var resolved = TaskTargets.Resolve(options.Value, request.Repository.Trim(), request.Members, request.BaseBranches);
                target = resolved.Target;
                if (resolved.Errors.Count > 0)
                {
                    errors["repository"] = [.. resolved.Errors];
                }
            }

            if (string.IsNullOrWhiteSpace(request.Title))
            {
                errors["title"] = ["Required."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var task = await store.CreateAsync(request.Repository.Trim(), request.Title.Trim(), request.Description ?? "", ct, target);
            return Results.Created($"/tasks/{task.Id}", task);
        });

        tasks.MapGet("/", (TaskStore store, CancellationToken ct) => store.ListAsync(ct));

        tasks.MapGet("/{id}", async (string id, TaskStore store, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } task
                ? Results.Ok(new TaskDetails(task, await store.GetRepositoriesAsync(id, ct), await store.GetChangesAsync(id, ct), await store.GetEventsAsync(id, ct)))
                : Results.NotFound());
    }
}
