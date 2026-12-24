using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Worker.Agents;
using AgentSwarm.Worker.Agents.Hc;
using AgentSwarm.Worker.Execution;
using AgentSwarm.Worker.Hooks;
using AgentSwarm.Worker.Workspaces;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;

namespace AgentSwarm.Worker;

/// <summary>Builds the worker's host.</summary>
public static class WorkerApp
{
    /// <summary>Name of the worker's Windows service.</summary>
    public const string ServiceName = "AgentSwarm-Worker";

    public static IHost Build(string[] args, Action<HostApplicationBuilder>? configure = null)
    {
        // A Windows service starts in the system folder, so as one the worker looks for its files next to itself.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
        });
        builder.Services.AddWindowsService(service => service.ServiceName = ServiceName);
        if (OperatingSystem.IsWindows() && !WindowsServiceHelpers.IsWindowsService())
        {
            // The host logs there by default, and a user without the right to write to it gets an exception from
            // every warning. Started by hand, the worker logs to its terminal.
            builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.None);
        }

        NodeConfiguration.AddFile(builder.Configuration, Environment.GetEnvironmentVariable(NodeConfiguration.Variable));
        configure?.Invoke(builder);

        var section = builder.Configuration.GetSection(WorkerOptions.Section);
        builder.Services.Configure<WorkerOptions>(section);
        builder.Services.Configure<AgentOptions>(agent => agent.Bind(builder.Configuration));
        builder.Services.Configure<SidecarOptions>(builder.Configuration.GetSection(SidecarOptions.Section));
        builder.Services.Configure<HcOptions>(builder.Configuration.GetSection(HcOptions.Section));
        var options = section.Get<WorkerOptions>() ?? new WorkerOptions();
        if (!Subjects.IsValidToken(options.Id))
        {
            throw new InvalidOperationException($"Worker id '{options.Id}' may contain only letters, digits, '-' and '_'.");
        }

        builder.Services.AddSwarmMessaging(options.Id, options.DatabasePath, options.NatsUrl, WorkerSchema.Migrations);
        builder.Services.AddSingleton<GitWorkspaceManager>();
        builder.Services.AddSingleton<RepositoryHooks>();
        AddAgentRuntime(builder, options);
        builder.Services.AddSingleton<WorkerCommandApplier>();
        builder.Services.AddHostedService<WorkerMessagingService>();
        builder.Services.AddHostedService<TaskExecutor>();
        return builder.Build();
    }

    private static void AddAgentRuntime(HostApplicationBuilder builder, WorkerOptions options)
    {
        var agent = new AgentOptions();
        agent.Bind(builder.Configuration);
        if (agent.Runtime == AgentRuntimeKind.Sidecar)
        {
            builder.Services.AddSingleton<IAgentRuntime, SidecarAgentRuntime>();
            return;
        }

        // A folder of the worker's own: what the sessions need written there is no business of the account's own Claude Code.
        var claudeFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath))!, "claude");
        builder.Services.PostConfigure<AgentOptions>(a => a.Environment.TryAdd(ClaudeFolder.Variable, claudeFolder));
        builder.Services.AddSingleton<HcClient>();
        builder.Services.AddSingleton<IAgentRuntime, HcAgentRuntime>();
    }
}
