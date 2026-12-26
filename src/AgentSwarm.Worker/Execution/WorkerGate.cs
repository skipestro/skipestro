namespace AgentSwarm.Worker.Execution;

/// <summary>Says whether the worker may take up tasks: not while the master refuses it, as after a change of the protocol.</summary>
public sealed class WorkerGate
{
    private volatile bool _refused;

    public bool TakesTasks => !_refused;

    public void Accept() => _refused = false;

    public void Refuse() => _refused = true;
}
