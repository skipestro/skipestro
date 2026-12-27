using AgentSwarm.Master.Catalog;

namespace AgentSwarm.Master.Tests;

/// <summary>A catalog that is what the test says; the settings' own entries, unless it is changed.</summary>
internal sealed class FakeCatalog(MasterOptions options) : ICatalog
{
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CatalogContent Current { get; private set; } = CatalogContent.Of(options);

    public Task ChangedAsync(CatalogContent seen, CancellationToken cancellationToken) =>
        ReferenceEquals(seen, Current) ? _changed.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

    public void Change(CatalogContent content)
    {
        var before = _changed;
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Current = content;
        before.SetResult();
    }
}
