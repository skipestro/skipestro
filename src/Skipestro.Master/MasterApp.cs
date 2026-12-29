using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Skipestro.Forges.Forgejo;
using Skipestro.Forges.GitHub;
using Skipestro.Master.Catalog;
using Skipestro.Master.Diffs;
using Skipestro.Master.Events;
using Skipestro.Master.Forges;
using Skipestro.Master.Mcp;
using Skipestro.Master.Nats;
using Skipestro.Master.Scheduling;
using Skipestro.Master.Tasks;
using Skipestro.Master.Tunnels;
using Skipestro.Master.Updates;
using Skipestro.Master.Usage;
using Skipestro.Master.Workers;
using Skipestro.Messaging;
using Skipestro.Messaging.Nats;
using Skipestro.Messaging.Releases;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master;

/// <summary>
/// Request body of POST /tasks. A task is on a repository alone or on a workspace with all its members, so one of the two is
/// named; with it goes, per repository, a base branch other than the catalog's and the name
/// of its task branch where the branch template should not make it. Without an agent or a model it runs on the master's default.
/// What it requires adds to what the catalog does. A draft waits for POST /tasks/{id}/queue, needs no description and takes its branches there.
/// </summary>
public sealed record CreateTaskRequest(
    string? Repository,
    string Title,
    string? Description,
    string? Workspace = null,
    IReadOnlyDictionary<string, string>? BaseBranches = null,
    string? Model = null,
    IReadOnlyDictionary<string, string>? Branches = null,
    bool Draft = false,
    string? Agent = null,
    IReadOnlyList<string>? Requires = null);

/// <summary>Optional request body of POST /tasks/{id}/retry: a note the agent gets with the task.</summary>
public sealed record RetryTaskRequest(string? Message = null);

/// <summary>
/// The body of POST /tasks/{id}/messages. The caller names the message, so that one sent again for want of an answer is not given to the agent twice.
/// A task whose agent does not work, as it was stopped or is in review, goes back to work for it only with <paramref name="Resume"/>.
/// With <paramref name="Comments"/> of GET /tasks/{id}/comments, which go along with the message, it may have no text of its own.
/// </summary>
public sealed record SendMessageRequest(string? Id, string? Text, bool Resume = false, IReadOnlyList<CommentReference>? Comments = null);

/// <summary>
/// The body of POST /tasks/{id}/send-back, whose message says what to change, and the optional one of
/// POST /tasks/{id}/decline, whose message says why.
/// </summary>
public sealed record ReviewTaskRequest(string? Message = null);

/// <summary>A task with its working copy, its pushed changes and its events, as GET /tasks/{id} returns it.</summary>
public sealed record TaskDetails(
    TaskView Task,
    IReadOnlyList<TaskRepositoryView> Repositories,
    IReadOnlyList<TaskChangeView> Changes,
    IReadOnlyList<TaskEventView> Events,
    IReadOnlyList<TaskRunView> Runs,
    string? Report);

/// <summary>Builds the master's web application: the HTTP API and the MCP server.</summary>
public static class MasterApp
{
    /// <summary>Name of the master's Windows service.</summary>
    public const string ServiceName = "Skipestro-Master";

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        // A Windows service starts in the system folder, so as one the master looks for its files next to itself.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
        });
        builder.Services.AddWindowsService(service => service.ServiceName = ServiceName);
        if (OperatingSystem.IsWindows() && !WindowsServiceHelpers.IsWindowsService())
        {
            // The host logs there by default, and a user without the right to write to it, such as one who came by SSH, gets an
            // exception from every warning. Started by hand the master logs to its terminal.
            builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.None);
        }

        NodeConfiguration.AddFile(builder.Configuration, Environment.GetEnvironmentVariable(NodeConfiguration.Variable));
        configure?.Invoke(builder);

        var section = builder.Configuration.GetSection(MasterOptions.Section);
        builder.Services.AddOptions<MasterOptions>().Bind(section).ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<MasterOptions>, MasterOptionsValidator>();
        var options = section.Get<MasterOptions>() ?? new MasterOptions();

        builder.Services.AddSwarmMessaging(options.NodeId, options.DatabasePath, options.NatsUrl, MasterSchema.Migrations, NoteStartAsync, ConnectAsMaster(options));
        builder.Services.AddSingleton<NatsAccess>();
        builder.Services.AddSingleton<NatsAccessService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<NatsAccessService>());
        builder.Services.AddSingleton<ApiKey>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ApiKey>());
        builder.Services.TryAddSingleton<TokenProtector>();
        builder.Services.AddSingleton<CatalogService>();
        builder.Services.AddSingleton<ICatalog>(services => services.GetRequiredService<CatalogService>());
        builder.Services.AddHostedService<CatalogLoader>();
        builder.Services.AddSingleton<TaskStore>();
        builder.Services.AddSingleton<SessionRuns>();
        builder.Services.AddSingleton<TaskCreation>();
        builder.Services.AddSingleton<TaskDrafts>();
        builder.Services.AddSingleton<TaskControl>();
        builder.Services.AddSingleton<TaskDeletion>();
        builder.Services.AddSingleton<TaskAttention>();
        builder.Services.AddSingleton<TaskBoard>();
        builder.Services.AddSingleton<Scheduler>();
        builder.Services.AddSingleton<WorkerEventApplier>();
        builder.Services.AddSingleton<UsagePricing>();
        builder.Services.AddSingleton<WorkerRegistry>();
        builder.Services.AddSingleton<WorkerReconciler>();
        builder.Services.AddSingleton<GitSignIns>();
        builder.Services.AddHostedService<MasterMessagingService>();
        builder.Services.AddHostedService<SchedulerService>();
        builder.Services.AddForgejo();
        builder.Services.AddGitHub();
        builder.Services.AddSingleton<IForgeRegistry, ForgeRegistry>();
        builder.Services.AddSingleton<RepositoryLookup>();
        builder.Services.AddSingleton<IssueImport>();
        builder.Services.AddSingleton<ForgeObserver>();
        builder.Services.AddSingleton<ForgePublisher>();
        builder.Services.AddSingleton<TaskReview>();
        builder.Services.AddSingleton<AgentDrafts>();
        builder.Services.AddSingleton<TaskComments>();
        builder.Services.AddSingleton<TaskChat>();
        builder.Services.AddSingleton<GitClones>();
        builder.Services.AddSingleton<TaskDiff>();
        builder.Services.AddHostedService<ForgeSyncService>();
        builder.Services.AddSingleton<TunnelStore>();
        builder.Services.AddSingleton<TunnelKey>();
        builder.Services.AddSingleton<TunnelConnection>();
        builder.Services.AddSingleton<WorkerSupervisor>();
        builder.Services.AddHostedService(services => services.GetRequiredService<WorkerSupervisor>());
        builder.Services.AddSingleton<TunnelService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<TunnelService>());
        builder.Services.TryAddSingleton<WorkerRelease>();
        builder.Services.AddSingleton<WorkerUpdates>();
        builder.Services.AddHostedService<WorkerUpdateService>();
        builder.Services.AddSingleton(services => ActivatorUtilities.CreateInstance<MasterUpdates>(services, new HttpClient()));
        builder.Services.AddHostedService(services => services.GetRequiredService<MasterUpdates>());

        // The API names enumerations, as it does the task states, rather than numbering them.
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddHealthChecks();
        if (options.Mcp.Enabled)
        {
            // Stateless: every call stands alone, so a client survives a restart of the master.
            builder.Services.AddMcpServer(server => server.ServerInfo = new() { Name = "skipestro", Version = NodeVersion.Current })
                .WithHttpTransport(http => http.Stateless = true)
                .WithTools<SwarmTools>(SwarmTools.Json);
        }

        var app = builder.Build();

        // The installer and the command ask these two without a key.
        app.Use(app.Services.GetRequiredService<ApiKey>().CheckAsync);
        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapGet("/version", () => new { Version = NodeVersion.Current }).AllowAnonymous();

        // A newer version of the master, and where one is looked for.
        app.MapGet("/update", (MasterUpdates updates) => updates.View());
        app.MapPut("/update/source", async (ReleaseSourceRequest request, MasterUpdates updates, CancellationToken ct) =>
        {
            var source = string.IsNullOrWhiteSpace(request.Source) ? null : request.Source;
            if (source is not null && !ReleaseFeed.IsAddress(source))
            {
                return Results.BadRequest(new { error = $"The master takes releases over https, or http on localhost, not from {source}." });
            }

            await updates.SetSourceAsync(source, ct);
            return Results.NoContent();
        });
        MapTaskApi(app);
        MapWorkerApi(app);
        CatalogApi.Map(app);
        MapTunnelApi(app);
        if (options.Mcp.Enabled)
        {
            app.MapMcp("/mcp");
        }

        return app;
    }

    // Before anything else of the master starts: from here on it may do what an older database would not know of.
    private static async Task NoteStartAsync(SqliteDatabase database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "INSERT OR IGNORE INTO node_starts (version, started_at) VALUES (@version, @now)",
            new { version = NodeVersion.Current.Split('+')[0], now = DateTimeOffset.UtcNow.ToString("O") });
    }

    private static void MapWorkerApi(WebApplication app)
    {
        var workers = app.MapGroup("/workers");
        workers.MapGet("/", (WorkerRegistry registry, CancellationToken ct) => registry.ListAsync(ct));

        // The icon a component of theirs names. As plain text: a browser would run a script in an SVG with the rights of this page.
        app.MapGet("/component-icons/{hash}", async (string hash, WorkerRegistry registry, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return await registry.FindIconAsync(hash, ct) is { } svg ? Results.Text(svg) : Results.NotFound();
        });

        // Takes a worker out of the swarm for good; its tasks move to other workers.
        workers.MapDelete("/{id}", async (string id, WorkerRegistry registry, CancellationToken ct) =>
            await registry.RemoveAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        // Starts a worker on its machine and keeps it running, or closes it and leaves it so. These need its tunnel's entry.
        // A machine may take longer to answer than the caller waits, and what was asked for is to be done all the same.
        workers.MapPost("/{id}/start", async (string id, WorkerSupervisor supervisor) =>
            Answer(await supervisor.StartWorkerAsync(id, app.Lifetime.ApplicationStopping)));
        workers.MapPost("/{id}/stop", async (string id, WorkerSupervisor supervisor) =>
            Answer(await supervisor.StopWorkerAsync(id, app.Lifetime.ApplicationStopping)));

        // Has a worker that is to change its version not wait for its task, or tries again after a failure.
        workers.MapPost("/{id}/update", async (string id, WorkerUpdates updates, CancellationToken ct) =>
            await updates.HurryAsync(id, ct)
                ? Results.Accepted()
                : Results.Conflict(new { error = "The worker is not to change its version: it has the master's already, or the master does not run it." }));
    }

    private static IResult Answer(ControlResult result) => result switch
    {
        { Known: false } => Results.NotFound(new { error = "The master knows no machine of a worker by that name." }),
        { Error: { } error } => Results.Json(new { error }, statusCode: StatusCodes.Status502BadGateway),
        _ => Results.NoContent(),
    };

    private static Func<NatsOpts, NatsOpts> ConnectAsMaster(MasterOptions options) =>
        nats => new NatsAccess(Options.Create(options)).Master?.SignIn(nats) ?? nats;

    private static void MapTunnelApi(WebApplication app)
    {
        // What a worker's machine has to let in, as a line of authorized_keys.
        app.MapGet("/tunnel-key", async (TunnelKey key, CancellationToken ct) => new { PublicKey = await key.GetPublicKeyAsync(ct) });

        var tunnels = app.MapGroup("/tunnels");
        tunnels.MapGet("/", (TunnelService service, CancellationToken ct) => service.ListAsync(ct));

        tunnels.MapPut("/{name}", async (string name, TunnelRequest request, TunnelService service, CancellationToken ct) =>
            request.Validate(name) is { Count: > 0 } errors
                ? Results.ValidationProblem(errors)
                : Results.Ok(await service.SaveAsync(new Tunnel(name, request.Target!, request.HostKeys!, request.Ports ?? []), ct)));

        tunnels.MapPut("/{name}/nats-key", async (string name, NatsKeyRequest request, TunnelStore store, NatsAccessService access, CancellationToken ct) =>
        {
            if (!NatsKey.IsPublic(request.PublicKey))
            {
                return Results.BadRequest(new { error = "That is not the public half of a key for NATS." });
            }

            try
            {
                if (!await store.SetNatsKeyAsync(name, request.PublicKey!, ct))
                {
                    return Results.NotFound(new { error = $"The master has no tunnel '{name}'." });
                }
            }
            catch (ArgumentException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }

            access.Change();
            return Results.NoContent();
        });

        tunnels.MapDelete("/{name}", async (string name, TunnelService service, NatsAccessService access, CancellationToken ct) =>
        {
            if (!await service.RemoveAsync(name, ct))
            {
                return Results.NotFound();
            }

            access.Change();
            return Results.NoContent();
        });
    }

    private static void MapTaskApi(WebApplication app)
    {
        app.MapGet("/board", (TaskBoard board, CancellationToken ct) => board.ListAsync(ct));

        var tasks = app.MapGroup("/tasks");

        tasks.MapPost("/", async (CreateTaskRequest request, TaskCreation creation, CancellationToken ct) =>
            await creation.CreateAsync(request, ct) switch
            {
                { Task: { } task } => Results.Created($"/tasks/{task.Id}", task),
                var invalid => Results.ValidationProblem(invalid.Errors),
            });

        // Makes a draft of one issue; the answer is the task it has if there is one already.
        tasks.MapPost("/import", async (ImportIssueRequest request, IssueImport import, TaskStore store, CancellationToken ct) =>
            await import.ImportAsync(request, ct) switch
            {
                { TaskId: { } id, Created: true } => Results.Created($"/tasks/{id}", await store.GetAsync(id, ct)),
                { TaskId: { } id } => Results.Ok(await store.GetAsync(id, ct)),
                var refused => Results.ValidationProblem(new Dictionary<string, string[]> { ["issue"] = [refused.Error!] }),
            });

        tasks.MapGet("/", (TaskStore store, CancellationToken ct) => store.ListAsync(ct));

        tasks.MapGet("/{id}", async (string id, TaskStore store, SessionRuns runs, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } task
                ? Results.Ok(new TaskDetails(
                    task,
                    await store.GetRepositoriesAsync(id, ct),
                    await store.GetChangesAsync(id, ct),
                    await store.GetEventsAsync(id, ct),
                    await runs.ListAsync(id, ct),
                    await runs.LastReportAsync(id, ct)))
                : Results.NotFound());

        // One run with its report, which the list of a task's runs leaves out.
        tasks.MapGet("/{id}/runs/{number:int}", async (string id, int number, SessionRuns runs, CancellationToken ct) =>
            await runs.GetAsync(id, number, ct) is { } run ? Results.Ok(run) : Results.NotFound());

        // What a task pushed to one repository: the changed files, and the diff of one of them. The fetch goes on if the caller gives up, as the
        // first one of a large repository may take longer than anybody waits; asked again, it is there.
        tasks.MapGet("/{id}/diff", (string id, string repository, TaskDiff diff) =>
            ShownAsync(diff.ListAsync(id, repository, app.Lifetime.ApplicationStopping), Results.NotFound()));
        tasks.MapGet("/{id}/diff/file", (string id, string repository, string commit, string path, TaskDiff diff, CancellationToken ct) =>
            ShownAsync(diff.ReadAsync(id, repository, commit, path, ct), Results.Conflict(new { error = "The task has pushed something else since." })));

        // Queues a draft for an agent, with the spec given or, unless it is of an issue, as it stands.
        tasks.MapPost("/{id}/queue", async (string id, QueueDraftRequest? request, TaskDrafts drafts, TaskStore store, CancellationToken ct) =>
            await drafts.QueueAsync(id, request, ct) switch
            {
                { Outcome: ControlOutcome.Done } => Results.Ok(await store.GetAsync(id, ct)),
                { Outcome: ControlOutcome.NotFound } => Results.NotFound(),
                { Outcome: ControlOutcome.Refused, Errors: var errors } => Results.ValidationProblem(errors),
                _ => Results.Conflict(new { error = "The task is no draft." }),
            });

        // Starts a failed or cancelled task again, optionally with a note for the agent.
        tasks.MapPost("/{id}/retry", async (string id, RetryTaskRequest? request, TaskStore store, CancellationToken ct) => await store.RetryAsync(id, ct, request?.Message) switch
        {
            RetryOutcome.Queued => Results.Ok(await store.GetAsync(id, ct)),
            RetryOutcome.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { error = "Only a failed or cancelled task can be started again." }),
        });

        // Stops a queued, assigned or running task; a stopped task is then continued, queued again or cancelled.
        // Removes a finished task with its events; its token usage stays in the statistics.
        tasks.MapDelete("/{id}", async (string id, TaskDeletion deletion, CancellationToken ct) => await deletion.DeleteAsync(id, ct) switch
        {
            ControlOutcome.Done => Results.NoContent(),
            ControlOutcome.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { error = TaskDeletion.WrongState }),
        });

        MapControl(tasks, "stop", (control, id, ct) => control.StopAsync(id, ct));
        MapControl(tasks, "continue", (control, id, ct) => control.ContinueAsync(id, ct));
        MapControl(tasks, "requeue", (control, id, ct) => control.RequeueAsync(id, ct));
        MapControl(tasks, "cancel", (control, id, ct) => control.CancelAsync(id, ct));

        // The conversation with a task's agent: all of it, or what is new after an item together with the person's messages, which may have been read since.
        tasks.MapGet("/{id}/chat", async (string id, long? after, TaskChat chat, CancellationToken ct) =>
            await chat.GetAsync(id, after ?? 0, ct) is { } view ? Results.Ok(view) : Results.NotFound());

        // Apart from the conversation, as the forges are asked for them.
        tasks.MapGet("/{id}/comments", async (string id, TaskComments comments, CancellationToken ct) =>
            await comments.GetAsync(id, ct) is { } view ? Results.Ok(view) : Results.NotFound());
        tasks.MapPost("/{id}/messages", async (string id, SendMessageRequest request, TaskChat chat, CancellationToken ct) =>
            await chat.SendAsync(id, request, ct) switch
            {
                { Outcome: ControlOutcome.Done } => Results.NoContent(),
                { Outcome: ControlOutcome.NotFound } => Results.NotFound(),
                var refused => Results.Conflict(new { error = refused.Error }),
            });

        // Decide on a task in review from here rather than on its pull requests.
        tasks.MapPost("/{id}/accept", (string id, TaskReview review, TaskStore store, CancellationToken ct) =>
            DecidedAsync(review.AcceptAsync(id, ct), id, store, ct));
        tasks.MapPost("/{id}/send-back", (string id, ReviewTaskRequest request, TaskReview review, TaskStore store, CancellationToken ct) =>
            DecidedAsync(review.SendBackAsync(id, request.Message, ct), id, store, ct));
        tasks.MapPost("/{id}/decline", (string id, ReviewTaskRequest? request, TaskReview review, TaskStore store, CancellationToken ct) =>
            DecidedAsync(review.DeclineAsync(id, request?.Message, ct), id, store, ct));
    }

    private static async Task<IResult> ShownAsync<T>(Task<T?> shown, IResult none)
        where T : class
    {
        try
        {
            return await shown is { } found ? Results.Ok(found) : none;
        }
        catch (GitException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> DecidedAsync(Task<ReviewDecision> decision, string id, TaskStore store, CancellationToken cancellationToken) =>
        await decision switch
        {
            { Outcome: ControlOutcome.Done } => Results.Ok(await store.GetAsync(id, cancellationToken)),
            { Outcome: ControlOutcome.NotFound } => Results.NotFound(),
            { Error: { } error } => Results.Conflict(new { error }),
            _ => Results.Conflict(new { error = "The task is not in review." }),
        };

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
