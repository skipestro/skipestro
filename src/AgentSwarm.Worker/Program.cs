using AgentSwarm.Worker;
using AgentSwarm.Worker.Agents.Hc;
using AgentSwarm.Worker.Updates;

if (args is [HookEvents.Command, var folder])
{
    // Run by a hook of an agent's session, not as a node.
    await using var input = Console.OpenStandardInput();
    HookEvents.Store(folder, input);
    return 0;
}

return await RunNodeAsync(args);

// Apart from the above, so that a hook, of which a session runs many, does not load what only the node needs.
static async Task<int> RunNodeAsync(string[] args)
{
    using var host = WorkerApp.Build(args);
    var gate = host.Services.GetRequiredService<WorkerGate>();
    await host.RunAsync();
    return gate.ExitCode;
}
