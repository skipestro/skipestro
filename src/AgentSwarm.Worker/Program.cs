using System.Text.Json;
using AgentSwarm.Messaging.Nats;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using AgentSwarm.Worker;
using AgentSwarm.Worker.Agents.Hc;
using AgentSwarm.Worker.Updates;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

if (args is [HookEvents.Command, var folder])
{
    // Run by a hook of an agent's session, not as a node.
    await using var input = Console.OpenStandardInput();
    HookEvents.Store(folder, input);
    return 0;
}

// Apart from the above, so that a hook, of which a session runs many, does not load what only the node needs.
return args switch
{
    [Preparation.Command, var version, var root] => await PrepareAsync(version, root),
    [SelfCheck.Command] => await CheckAsync(),
    ["nats-key"] => MakeNatsKey(),
    _ => await RunNodeAsync(args),
};

static async Task<int> RunNodeAsync(string[] args)
{
    using var host = WorkerApp.Build(args);
    await host.RunAsync();
    return 0;
}

// Run by control.ps1, which passes on the line of JSON this writes.
static async Task<int> PrepareAsync(string version, string root)
{
    using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(20));
    try
    {
        using var host = BuildSilent();
        var services = host.Services;
        await new Preparation(
            services.GetRequiredService<INatsConnection>(),
            services.GetRequiredService<ReleaseStore>(),
            services.GetRequiredService<ReleaseTrust>(),
            services.GetRequiredService<SqliteDatabase>(),
            root,
            services.GetRequiredService<IOptions<WorkerOptions>>().Value.ResolvedNatsKeyPath).RunAsync(version, limit.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { state = "Prepared" }));
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { error = ex.Message, again = ex is NatsException or OperationCanceledException }));
        return 1;
    }
}

// Run by the installer, so that the master can let the worker in before it first starts.
static int MakeNatsKey()
{
    using var host = BuildSilent();
    NatsKey.Load(host.Services.GetRequiredService<IOptions<WorkerOptions>>().Value.ResolvedNatsKeyPath);
    return 0;
}

static async Task<int> CheckAsync()
{
    try
    {
        using var host = BuildSilent();
        await SelfCheck.RunAsync(host.Services, CancellationToken.None);
        return 0;
    }
    catch (Exception ex)
    {
        await Console.Error.WriteLineAsync(ex.Message.ReplaceLineEndings(" "));
        return 1;
    }
}

static IHost BuildSilent() => WorkerApp.Build([], builder => builder.Logging.ClearProviders());
