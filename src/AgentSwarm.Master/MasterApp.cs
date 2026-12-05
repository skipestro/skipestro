using AgentSwarm.Master.Components;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Forges;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master;

/// <summary>
/// Request body of POST /tasks. A task on a repository of a workspace runs in that workspace, with
/// the members named here (or its defaults) and, per repository, a base branch other than the catalog's.
/// Without a model it runs on the master's default.
/// </summary>
public sealed record CreateTaskRequest(
    string Repository,
    string Title,
    string Description,
    IReadOnlyList<string>? Members = null,
    IReadOnlyDictionary<string, string>? BaseBranches = null,
    string? Model = null);

/// <summary>Optional request body of POST /tasks/{id}/retry: a note the agent gets with the task.</summary>
public sealed record RetryTaskRequest(string? Message = null);

/// <summary>A task with its working copy, its pushed changes and its events, as GET /tasks/{id} returns it.</summary>
public sealed record TaskDetails(
    TaskView Task,
    IReadOnlyList<TaskRepositoryView> Repositories,
    IReadOnlyList<TaskChangeView> Changes,
    IReadOnlyList<TaskEventView> Events);

/// <summary>Builds the master's web application: the HTTP API and the web UI.</summary>
public static class MasterApp
{
    /// <summary>Name of the master's Windows service.</summary>
    public const string ServiceName = "AgentSwarm-Master";

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        // The application name picks the static assets manifest; pinned so that a host started from
        // another assembly, such as a test, still finds the master's web UI assets. A Windows service
        // starts in the system folder, so as one the master looks for its files next to itself.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(MasterApp).Assembly.GetName().Name,
            ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
        });
        builder.Services.AddWindowsService(service => service.ServiceName = ServiceName);
        NodeConfiguration.AddFile(builder.Configuration, Environment.GetEnvironmentVariable(NodeConfiguration.Variable));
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

        // The API names enumerations, as it does the task states, rather than numbering them.
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddHealthChecks();

        var app = builder.Build();
        app.UseAntiforgery();
        app.MapHealthChecks("/health");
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

            var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
            var task = await store.CreateAsync(request.Repository.Trim(), request.Title.Trim(), request.Description ?? "", ct, target, model);
            return Results.Created($"/tasks/{task.Id}", task);
        });

        tasks.MapGet("/", (TaskStore store, CancellationToken ct) => store.ListAsync(ct));

        tasks.MapGet("/{id}", async (string id, TaskStore store, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } task
                ? Results.Ok(new TaskDetails(task, await store.GetRepositoriesAsync(id, ct), await store.GetChangesAsync(id, ct), await store.GetEventsAsync(id, ct)))
                : Results.NotFound());

        // Starts a failed or cancelled task again, optionally with a note for the agent.
        tasks.MapPost("/{id}/retry", async (string id, RetryTaskRequest? request, TaskStore store, CancellationToken ct) => await store.RetryAsync(id, ct, request?.Message) switch
        {
            RetryOutcome.Queued => Results.Ok(await store.GetAsync(id, ct)),
            RetryOutcome.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { error = "Only a failed or cancelled task can be started again." }),
        });
    }
}
