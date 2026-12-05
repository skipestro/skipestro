using AgentSwarm.Master.Components;
using AgentSwarm.Master.Events;
using AgentSwarm.Master.Forges;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Usage;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;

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

/// <summary>The body of POST /tasks/{id}/answers: an answer to each open question of the task.</summary>
public sealed record AnswerTaskRequest(IReadOnlyList<QuestionAnswer>? Answers);

/// <summary>
/// A task with its working copy, its pushed changes, its events and the questions its agent asked, as GET /tasks/{id}
/// returns it.
/// </summary>
public sealed record TaskDetails(
    TaskView Task,
    IReadOnlyList<TaskRepositoryView> Repositories,
    IReadOnlyList<TaskChangeView> Changes,
    IReadOnlyList<TaskEventView> Events,
    IReadOnlyList<QuestionView> Questions);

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
        builder.Services.AddSingleton<TaskControl>();
        builder.Services.AddSingleton<TaskQuestions>();
        builder.Services.AddSingleton<TaskDeletion>();
        builder.Services.AddSingleton<TaskAttention>();
        builder.Services.AddSingleton<Scheduler>();
        builder.Services.AddSingleton<WorkerEventApplier>();
        builder.Services.AddSingleton<UsagePricing>();
        builder.Services.AddSingleton<UsageReport>();
        builder.Services.AddSingleton<WorkerRegistry>();
        builder.Services.AddHostedService<MasterMessagingService>();
        builder.Services.AddHostedService<SchedulerService>();
        builder.Services.AddSingleton<IForgeRegistry, ForgeRegistry>();
        builder.Services.AddSingleton<ForgeSynchronizer>();
        builder.Services.AddHostedService<ForgeSyncService>();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddFluentUIComponents();

        // The API names enumerations, as it does the task states, rather than numbering them.
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddHealthChecks();

        var app = builder.Build();
        app.UseAntiforgery();
        app.MapHealthChecks("/health");
        app.MapGet("/version", () => new { Version = NodeVersion.Current });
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

        tasks.MapGet("/{id}", async (string id, TaskStore store, TaskQuestions questions, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } task
                ? Results.Ok(new TaskDetails(
                    task,
                    await store.GetRepositoriesAsync(id, ct),
                    await store.GetChangesAsync(id, ct),
                    await store.GetEventsAsync(id, ct),
                    await questions.ListAsync(id, ct)))
                : Results.NotFound());

        // Answers the open questions of a task waiting for answers, which carries it on.
        tasks.MapPost("/{id}/answers", async (string id, AnswerTaskRequest request, TaskQuestions questions, TaskStore store, CancellationToken ct) =>
            await questions.AnswerAsync(id, request.Answers ?? [], ct) switch
            {
                { Outcome: AnswerOutcome.Sent } => Results.Ok(await store.GetAsync(id, ct)),
                { Outcome: AnswerOutcome.NotFound } => Results.NotFound(),
                { Outcome: AnswerOutcome.Invalid, Error: var error } => Results.ValidationProblem(new Dictionary<string, string[]> { ["answers"] = [error!] }),
                _ => Results.Conflict(new { error = "The task waits for no answers." }),
            });

        // Starts a failed or cancelled task again, optionally with a note for the agent.
        tasks.MapPost("/{id}/retry", async (string id, RetryTaskRequest? request, TaskStore store, CancellationToken ct) => await store.RetryAsync(id, ct, request?.Message) switch
        {
            RetryOutcome.Queued => Results.Ok(await store.GetAsync(id, ct)),
            RetryOutcome.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { error = "Only a failed or cancelled task can be started again." }),
        });

        // Stops a queued, assigned or running task; a stopped task is then continued, queued again or cancelled.
        // Removes a finished task with its events and decisions; its token usage stays in the statistics.
        tasks.MapDelete("/{id}", async (string id, TaskDeletion deletion, CancellationToken ct) => await deletion.DeleteAsync(id, ct) switch
        {
            ControlOutcome.Done => Results.NoContent(),
            ControlOutcome.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { error = "Only a task that is done, failed or cancelled can be deleted." }),
        });

        MapControl(tasks, "stop", (control, id, ct) => control.StopAsync(id, ct));
        MapControl(tasks, "continue", (control, id, ct) => control.ContinueAsync(id, ct));
        MapControl(tasks, "requeue", (control, id, ct) => control.RequeueAsync(id, ct));
        MapControl(tasks, "cancel", (control, id, ct) => control.CancelAsync(id, ct));
    }

    private static void MapControl(
        RouteGroupBuilder tasks,
        string action,
        Func<TaskControl, string, CancellationToken, Task<ControlOutcome>> run) =>
        tasks.MapPost("/{id}/" + action, async (string id, TaskControl control, TaskStore store, CancellationToken ct) => await run(control, id, ct) switch
        {
            ControlOutcome.Done => Results.Ok(await store.GetAsync(id, ct)),
            ControlOutcome.NotFound => Results.NotFound(),
            ControlOutcome.StillStopping => Results.Conflict(new { error = "The worker has not confirmed the stop yet." }),
            _ => Results.Conflict(new { error = $"The task is not in a state to {action}." }),
        });
}
