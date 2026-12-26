using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Updater;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Runs as a service with the system's rights, only while it updates; the installer registers it with its arguments.
if (!OperatingSystem.IsWindows())
{
    await Console.Error.WriteLineAsync("The updater replaces Windows services.");
    return 1;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(service => service.ServiceName = UpdaterStatus.ServiceName);
builder.Services.AddSingleton(builder.Configuration.Get<UpdaterOptions>() ?? new UpdaterOptions());
builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromMinutes(30) });
builder.Services.AddSingleton<IMasterService, WindowsMasterService>();
builder.Services.AddSingleton(ReleaseTrust.BuiltIn);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MasterUpdater>();
builder.Services.AddHostedService<UpdateOnce>();
using var host = builder.Build();
await host.RunAsync();
return 0;

/// <summary>Updates once and ends the service.</summary>
internal sealed class UpdateOnce(MasterUpdater updater, IHostApplicationLifetime lifetime, ILogger<UpdateOnce> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Lets the service manager see it started.
        await Task.Yield();
        try
        {
            // Not cut short by a stop: half-way there may be no master.
            await updater.RunAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The update failed.");
        }

        lifetime.StopApplication();
    }
}
