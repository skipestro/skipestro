using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace AgentSwarm.Updater;

/// <summary>The master's service, to stop and start.</summary>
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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private bool _keptDown;

    public void Stop(bool keepDown = false)
    {
        if (keepDown)
        {
            _keptDown = true;
            Configure("disabled");
        }

        using var service = new ServiceController("AgentSwarm-Master");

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
        if (_keptDown)
        {
            Configure("auto");
            _keptDown = false;
        }

        using var service = new ServiceController("AgentSwarm-Master");
        if (service.Status == ServiceControllerStatus.Stopped)
        {
            service.Start();
        }
    }

    private static void Configure(string start)
    {
        using var process = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "sc.exe"), ["config", "AgentSwarm-Master", "start=", start]) { CreateNoWindow = true })!;
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc.exe could not change the master's service (exit code {process.ExitCode}).");
        }
    }
}
