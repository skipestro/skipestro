namespace AgentSwarm.Worker.Updates;

/// <summary>
/// Says whether the worker may take up tasks: not before the master has taken in a version on trial, since what it did would
/// be undone by going back; not while the master refuses it; and not once it is about to change its version.
/// </summary>
public sealed class WorkerGate(Launcher? launcher = null)
{
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _trial = launcher?.IsTrial == true;
    private volatile bool _refused;
    private volatile bool _updating;

    /// <summary>What the process is to end with.</summary>
    public int ExitCode { get; private set; }

    public bool TakesTasks => !_refused && !_updating;

    /// <summary>Completes at once, or for a version on trial once the master has taken it in.</summary>
    public Task WaitUntilOpenAsync(CancellationToken cancellationToken) =>
        _trial ? _opened.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

    /// <summary>The master has taken the worker in.</summary>
    public void Accept()
    {
        _refused = false;
        if (_trial && !_opened.Task.IsCompleted)
        {
            launcher!.Accept();
            _opened.TrySetResult();
        }
    }

    public void Refuse() => _refused = true;

    /// <summary>Takes up no more tasks and completes when none runs.</summary>
    public Task DrainAsync()
    {
        _updating = true;
        return _idle.Task;
    }

    /// <summary>Told by the executor on every round.</summary>
    internal void Report(bool running)
    {
        if (_updating && !running)
        {
            _idle.TrySetResult();
        }
    }

    public void EndWith(int exitCode) => ExitCode = exitCode;
}
