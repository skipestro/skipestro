using AgentSwarm.Worker;
using AgentSwarm.Worker.Agents.Hc;

if (args is [HookEvents.Command, var folder])
{
    // Run by a hook of an agent's session, not as a node.
    await using var input = Console.OpenStandardInput();
    HookEvents.Store(folder, input);
    return;
}

using var host = WorkerApp.Build(args);
await host.RunAsync();
