using AgentSwarm.Worker;

using var host = WorkerApp.Build(args);
await host.RunAsync();
