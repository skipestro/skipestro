using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Execution;
using AgentSwarm.Worker.Workspaces;

namespace AgentSwarm.Worker;

/// <summary>Builds the worker's host.</summary>
public static class WorkerApp
{
    public static IHost Build(string[] args, Action<HostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        configure?.Invoke(builder);

        var section = builder.Configuration.GetSection(WorkerOptions.Section);
        builder.Services.Configure<WorkerOptions>(section);
        builder.Services.Configure<SidecarOptions>(builder.Configuration.GetSection(SidecarOptions.Section));
        var options = section.Get<WorkerOptions>() ?? new WorkerOptions();
        if (!Subjects.IsValidToken(options.Id))
        {
            throw new InvalidOperationException($"Worker id '{options.Id}' may contain only letters, digits, '-' and '_'.");
        }

        builder.Services.AddSwarmMessaging(options.Id, options.DatabasePath, options.NatsUrl, WorkerSchema.Migrations);
        builder.Services.AddSingleton<GitWorkspaceManager>();
        builder.Services.AddSingleton<IAgentRuntime, SidecarAgentRuntime>();
        builder.Services.AddSingleton<WorkerCommandApplier>();
        builder.Services.AddHostedService<WorkerMessagingService>();
        builder.Services.AddHostedService<TaskExecutor>();
        return builder.Build();
    }
}
