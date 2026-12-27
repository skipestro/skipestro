using AgentSwarm.Master;
using AgentSwarm.Master.Nats;

if (args is [NatsAccess.Command])
{
    // Run by the installer, as NATS starts before the master.
    await using var silent = MasterApp.Build([], builder => builder.Logging.ClearProviders());
    silent.Services.GetRequiredService<NatsAccess>().Prepare();
    return;
}

var app = MasterApp.Build(args);
await app.RunAsync();
