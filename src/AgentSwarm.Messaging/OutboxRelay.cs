using AgentSwarm.Messaging.Sqlite;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentSwarm.Messaging;

/// <summary>
/// Publishes unsent outbox rows in the order they were written and marks each one sent
/// once the broker acknowledges it. After a restart it resends whatever is still unsent;
/// the broker's duplicate window and the receiver's inbox absorb the copies.
/// </summary>
public sealed class OutboxRelay : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private const int BatchSize = 100;

    private readonly SqliteDatabase _database;
    private readonly IMessagePublisher _publisher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxRelay> _logger;
    private readonly SemaphoreSlim _signal = new(0, 1);

    public OutboxRelay(
        SqliteDatabase database,
        IMessagePublisher publisher,
        Outbox outbox,
        TimeProvider timeProvider,
        ILogger<OutboxRelay> logger)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        _database = database;
        _publisher = publisher;
        _timeProvider = timeProvider;
        _logger = logger;
        outbox.Enqueued += Wake;
    }

    /// <summary>Publishes every unsent row once. Returns the number of rows sent.</summary>
    public async Task<int> PublishPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenAsync(cancellationToken);
        var rows = (await connection.QueryAsync<OutboxRow>(
            """
            SELECT message_id AS MessageId, subject AS Subject, body AS Body
            FROM outbox
            WHERE sent_at IS NULL
            ORDER BY rowid
            LIMIT @BatchSize
            """,
            new { BatchSize })).ToList();

        foreach (var row in rows)
        {
            await _publisher.PublishAsync(row.Subject, Guid.Parse(row.MessageId), row.Body, cancellationToken);
            await connection.ExecuteAsync(
                "UPDATE outbox SET sent_at = @SentAt WHERE message_id = @MessageId",
                new { SentAt = _timeProvider.GetUtcNow().ToString("O"), row.MessageId });
        }

        return rows.Count;
    }

    public override void Dispose()
    {
        _signal.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var sent = await PublishPendingAsync(stoppingToken);
                if (sent == BatchSize)
                {
                    continue;
                }

                await _signal.WaitAsync(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Publishing the outbox failed; retrying in {Delay}.", RetryDelay);
                await Task.Delay(RetryDelay, _timeProvider, stoppingToken);
            }
        }
    }

    private void Wake()
    {
        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    private sealed class OutboxRow
    {
        public string MessageId { get; init; } = "";

        public string Subject { get; init; } = "";

        public byte[] Body { get; init; } = [];
    }
}
