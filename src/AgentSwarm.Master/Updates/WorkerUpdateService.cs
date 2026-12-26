using System.Collections.Concurrent;
using AgentSwarm.Master.Tunnels;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Releases;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Updates;

/// <summary>
/// Hands the worker's build that came with the master to NATS and brings the workers the master runs to it, by commands to
/// their machines over SSH. A machine that cannot be reached is no failure: its worker's change goes on once it is back.
/// </summary>
public sealed class WorkerUpdateService(
    ReleaseStore store,
    WorkerRelease release,
    WorkerUpdates updates,
    WorkerSupervisor supervisor,
    IOptions<MasterOptions> options,
    TimeProvider timeProvider,
    ILogger<WorkerUpdateService> logger) : BackgroundService
{
    private static readonly TimeSpan PublishRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, Task> _steps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    private UpdateOptions Settings => options.Value.Updates;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await PublishAsync(stoppingToken);
            using var timer = new PeriodicTimer(Settings.CheckInterval, timeProvider);
            do
            {
                try
                {
                    var going = await updates.PlanAsync(stoppingToken);
                    foreach (var past in _attempts.Keys.Except(going.Select(u => u.WorkerId)))
                    {
                        _attempts.TryRemove(past, out _);
                    }

                    foreach (var update in going)
                    {
                        // Side by side, as fetching a version may take long.
                        if (!_steps.TryGetValue(update.WorkerId, out var step) || step.IsCompleted)
                        {
                            _steps[update.WorkerId] = AdvanceGuardedAsync(update, stoppingToken);
                        }
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not look which workers to update.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The rows say where to go on.
        }

        await Task.WhenAll(_steps.Values);
    }

    private async Task PublishAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(PublishTimeout);
                await release.PublishAsync(store, NodeVersion.Current, limit.Token);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not hand the worker's build to NATS ({Reason}); trying again.", ex.Message);
                await Task.Delay(PublishRetryDelay, timeProvider, stoppingToken);
            }
        }
    }

    private async Task AdvanceGuardedAsync(PlannedUpdate update, CancellationToken cancellationToken)
    {
        try
        {
            await AdvanceAsync(update, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Left where it is.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not go on with the update of worker {Worker}.", update.WorkerId);
        }
    }

    /// <summary>Takes the step the change is at, if it is time. Exposed for tests.</summary>
    internal async Task AdvanceAsync(PlannedUpdate update, CancellationToken cancellationToken)
    {
        if (update.State == UpdateState.Draining)
        {
            if (await updates.BeginSwitchAsync(update, cancellationToken))
            {
                logger.LogInformation("Worker {Worker} changes from {Current} to {Version}.", update.WorkerId, update.Current, update.Version);
                await AdvanceAsync(update with { State = UpdateState.Switching }, cancellationToken);
            }

            return;
        }

        var attempt = _attempts.GetValueOrDefault(update.WorkerId);
        if (attempt is not null && (attempt.Version != update.Version || attempt.State != update.State))
        {
            attempt = null;
        }

        var now = timeProvider.GetUtcNow();
        if (attempt?.RegistersBy is { } deadline)
        {
            // The plan drops the change as soon as the new version registers.
            if (now >= deadline)
            {
                await FailAsync(
                    update,
                    $"It was started but has not registered within {Settings.RegisterTimeout.TotalMinutes:0} minutes; its terminal in Herdr says why.",
                    unchanged: false,
                    cancellationToken);
            }

            return;
        }

        if (now < attempt?.NextAt)
        {
            return;
        }

        var preparing = update.State == UpdateState.Preparing;
        var answer = preparing
            ? await supervisor.PrepareAsync(update, Settings.PrepareTimeout, cancellationToken)
            : await supervisor.SwitchAsync(update, Settings.SwitchTimeout, cancellationToken);
        now = timeProvider.GetUtcNow();
        if (answer is null)
        {
            // Told to stop meanwhile.
            return;
        }

        if (answer.Error is { } error)
        {
            if (!answer.Again)
            {
                await FailAsync(update, error, answer.Unchanged, cancellationToken);
                return;
            }

            if (attempt?.Error != error)
            {
                logger.LogWarning("The update of worker {Worker} to {Version} has to wait: {Reason}", update.WorkerId, update.Version, error);
            }

            _attempts[update.WorkerId] = new Attempt(update.Version, update.State, now + Settings.RetryDelay, null, error);
            return;
        }

        if (preparing)
        {
            logger.LogInformation("Version {Version} is ready on the machine of worker {Worker}.", update.Version, update.WorkerId);
            await updates.DrainAsync(update, cancellationToken);
        }
        else
        {
            _attempts[update.WorkerId] = new Attempt(update.Version, update.State, now, now + Settings.RegisterTimeout, null);
        }
    }

    private async Task FailAsync(PlannedUpdate update, string error, bool unchanged, CancellationToken cancellationToken)
    {
        logger.LogError("The update of worker {Worker} to {Version} failed: {Reason}", update.WorkerId, update.Version, error);
        _attempts.TryRemove(update.WorkerId, out _);
        await updates.FailAsync(update, error, unchanged, cancellationToken);
    }

    /// <summary>What was tried last: when to try again, or by when the new version is to register.</summary>
    private sealed record Attempt(string Version, UpdateState State, DateTimeOffset NextAt, DateTimeOffset? RegistersBy, string? Error);
}
