using System.Text.Json;
using AgentSwarm.Master.Tunnels;
using AgentSwarm.Messaging.Nats;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace AgentSwarm.Master.Nats;

/// <summary>Brings who NATS lets in to what the <see cref="TunnelStore"/> says, at the start and after every change.</summary>
public sealed class NatsAccessService(
    NatsAccess access, TunnelStore tunnels, IOptions<MasterOptions> options, TimeProvider timeProvider, ILogger<NatsAccessService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _changed = new(0);

    /// <summary>A worker's key came or went.</summary>
    public void Change() => _changed.Release();

    public override void Dispose()
    {
        _changed.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!access.IsManaged)
        {
            return;
        }

        while (true)
        {
            var wait = Timeout.InfiniteTimeSpan;
            try
            {
                var workers = await tunnels.ListNatsWorkersAsync(stoppingToken);
                access.Write(workers);
                await ReloadAsync(stoppingToken);
                logger.LogInformation("NATS lets in the workers {Workers}.", workers.Count == 0 ? "(none yet)" : string.Join(", ", workers.Select(w => w.Id)));
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("NATS did not take who it is to let in ({Reason}); trying again.", ex.Message);
                wait = RetryDelay;
            }

            // Cut short only by a change, so that one does not wait for the next try.
            await _changed.WaitAsync(wait, stoppingToken);
        }
    }

    private async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NatsConnection(access.System.SignIn(new NatsOpts { Url = options.Value.NatsUrl, Name = "agentswarm-access" }));
        await connection.ConnectAsync().AsTask().WaitAsync(AnswerTimeout, timeProvider, cancellationToken);
        var reply = await connection.RequestAsync<byte[], byte[]>(
            $"$SYS.REQ.SERVER.{connection.ServerInfo!.Id}.RELOAD",
            [],
            requestSerializer: NatsRawSerializer<byte[]>.Default,
            replySerializer: NatsRawSerializer<byte[]>.Default,
            replyOpts: new NatsSubOpts { Timeout = AnswerTimeout },
            cancellationToken: cancellationToken);
        using var answer = JsonDocument.Parse(reply.Data ?? throw new InvalidOperationException("The server said nothing."));
        if (answer.RootElement.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException(error.ToString());
        }
    }
}
