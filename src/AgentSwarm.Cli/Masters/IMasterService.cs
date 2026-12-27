using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace AgentSwarm.Cli.Masters;

/// <summary>The master's service, to stop and start; nothing happens where it is not registered.</summary>
internal interface IMasterService
{
    /// <param name="keepDown">
    /// Windows is not to start it again either, as it does some time after a crash. Lifted by <see cref="Start"/>.
    /// </param>
    void Stop(bool keepDown = false);

    void Start();
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsMasterService : IMasterService
{
    private const string Name = "AgentSwarm-Master";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private bool _keptDown;

    public void Stop(bool keepDown = false)
    {
        using var service = Find();
        if (service is null)
        {
            return;
        }

        if (keepDown)
        {
            _keptDown = true;
            Configure("disabled");
        }

        // One that crashed is started again by Windows after a while, so it may be on its way up.
        if (service.Status == ServiceControllerStatus.StartPending)
        {
            service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
        }

        if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
        {
            service.Stop();
        }

        service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }

    public void Start()
    {
        using var service = Find();
        if (service is null)
        {
            return;
        }

        if (_keptDown)
        {
            Configure("auto");
            _keptDown = false;
        }

        if (service.Status == ServiceControllerStatus.Stopped)
        {
            service.Start();
        }
    }

    private static ServiceController? Find()
    {
        var service = new ServiceController(Name);
        try
        {
            _ = service.Status;
            return service;
        }
        catch (InvalidOperationException)
        {
            service.Dispose();
            return null;
        }
    }

    private static void Configure(string start)
    {
        using var process = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "sc.exe"), ["config", Name, "start=", start]) { CreateNoWindow = true })!;
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc.exe could not change the master's service (exit code {process.ExitCode}).");
        }
    }
}
