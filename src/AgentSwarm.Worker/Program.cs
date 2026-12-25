using AgentSwarm.Worker;
using AgentSwarm.Worker.Agents.Hc;

if (args is [HookEvents.Command, var folder])
{
    // Run by a hook of an agent's session, not as a node.
    await using var input = Console.OpenStandardInput();
    HookEvents.Store(folder, input);
    return;
}

await RunNodeAsync(args);

// Apart from the above, so that a hook, of which a session runs many, does not load what only the node needs.
static async Task RunNodeAsync(string[] args)
{
    using var host = WorkerApp.Build(args);
    await host.RunAsync();
}
