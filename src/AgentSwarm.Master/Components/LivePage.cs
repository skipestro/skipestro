using Microsoft.AspNetCore.Components;

namespace AgentSwarm.Master.Components;

/// <summary>
/// A page that reloads its data every second while it is open. Over the interactive server
/// connection only what changed reaches the browser, so the page follows tasks as they run.
/// </summary>
public abstract class LivePage : ComponentBase, IAsyncDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stop = new();
    private Task? _refreshing;

    protected abstract Task LoadAsync(CancellationToken cancellationToken);

    protected override Task OnParametersSetAsync() => LoadAsync(_stop.Token);

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender && RendererInfo.IsInteractive)
        {
            _refreshing = RefreshAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_refreshing is not null)
        {
            try
            {
                await _refreshing;
            }
            catch (OperationCanceledException)
            {
                // Stopped with the page.
            }
        }

        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task RefreshAsync()
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        while (await timer.WaitForNextTickAsync(_stop.Token))
        {
            await InvokeAsync(async () =>
            {
                await LoadAsync(_stop.Token);
                StateHasChanged();
            });
        }
    }
}
