using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;
using Skipestro.Contracts;
using Skipestro.Messaging;
using Skipestro.Messaging.Nats;
using Skipestro.Worker.Agents;
using Skipestro.Worker.Agents.Claude;
using Skipestro.Worker.Agents.Hc;
using Skipestro.Worker.Agents.Qwen;
using Skipestro.Worker.Components;
using Skipestro.Worker.Execution;
using Skipestro.Worker.Hooks;
using Skipestro.Worker.Workspaces;

namespace Skipestro.Worker;

/// <summary>Builds the worker's host.</summary>
public static class WorkerApp
{
    public static IHost Build(string[] args, Action<HostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        if (OperatingSystem.IsWindows())
        {
            // The host logs there by default, and a user without the right to write to it gets an exception from
            // every warning. The worker logs to its terminal.
            builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.None);
        }

        NodeConfiguration.AddFile(builder.Configuration, Environment.GetEnvironmentVariable(NodeConfiguration.Variable));
        configure?.Invoke(builder);

        var section = builder.Configuration.GetSection(WorkerOptions.Section);
        builder.Services.Configure<WorkerOptions>(section);
        builder.Services.Configure<HcOptions>(builder.Configuration.GetSection(HcOptions.Section));
        var options = section.Get<WorkerOptions>() ?? new WorkerOptions();
        if (!Subjects.IsValidToken(options.Id))
        {
            throw new InvalidOperationException($"Worker id '{options.Id}' may contain only letters, digits, '-' and '_'.");
        }

        builder.Services.AddSwarmMessaging(
            options.Id,
            options.DatabasePath,
            options.NatsUrl,
            WorkerSchema.Migrations,
            connect: nats => NatsKey.Load(options.ResolvedNatsKeyPath).SignIn(nats) with { InboxPrefix = Subjects.WorkerInbox(options.Id) });
        builder.Services.AddSingleton<IGitSignIns, MasterGitSignIns>();
        builder.Services.AddSingleton<GitWorkspaceManager>();
        builder.Services.AddSingleton<ComponentChecker>();
        builder.Services.AddSingleton<RepositoryHooks>();
        AddAgents(builder, options);
        builder.Services.AddSingleton<WorkerCommandApplier>();
        builder.Services.AddSingleton<WorkerGate>();
        builder.Services.AddSingleton<IDraftSender, DraftSender>();
        builder.Services.AddHostedService<WorkerMessagingService>();
        builder.Services.AddHostedService<TaskExecutor>();
        return builder.Build();
    }

    private static void AddAgents(HostApplicationBuilder builder, WorkerOptions options)
    {
        var agents = new AgentsOptions();
        agents.Bind(builder.Configuration);
        string[] known = [ClaudeAgent.AgentName, QwenAgent.AgentName];
        if (agents.ByName.Keys.Except(known).FirstOrDefault() is { } unknown)
        {
            throw new InvalidOperationException($"This worker does not know the agent '{unknown}' of its settings; it knows {string.Join(", ", known)}.");
        }

        // Folders of the worker's own: what the sessions need written there is no business of the account's own agents.
        var data = Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath))!;
        if (agents.ByName.TryGetValue(ClaudeAgent.AgentName, out var claude))
        {
            claude.Environment.TryAdd(ClaudeFolder.Variable, Path.Combine(data, "claude"));
            builder.Services.AddSingleton<ITerminalAgent, ClaudeAgent>();
        }

        if (agents.ByName.TryGetValue(QwenAgent.AgentName, out var qwen))
        {
            qwen.Environment.TryAdd(QwenAgent.FolderVariable, Path.Combine(data, "qwen"));
            builder.Services.AddSingleton<ITerminalAgent, QwenAgent>();
        }

        builder.Services.AddSingleton(Options.Create(agents));
        builder.Services.AddSingleton<HcClient>();
        builder.Services.AddSingleton<IAgentRuntime, HcAgentRuntime>();
    }
}
