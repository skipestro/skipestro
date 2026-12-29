using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Skipestro.Contracts;

namespace Skipestro.Worker.Execution;

/// <summary>Shows what an agent is writing to whoever follows its task.</summary>
public interface IDraftSender
{
    Task SendAsync(MessageDraft draft, CancellationToken cancellationToken);
}

/// <summary>
/// Publishes drafts straight to NATS, not through the outbox: they are not worth keeping, and come several times a second. Without a
/// connection they are dropped, so that the session does not wait for one.
/// </summary>
internal sealed class DraftSender(INatsConnection nats, IOptions<WorkerOptions> options, ILogger<DraftSender> logger) : IDraftSender
{
    private readonly string _subject = Subjects.WorkerDraft(options.Value.Id);

    public async Task SendAsync(MessageDraft draft, CancellationToken cancellationToken)
    {
        if (nats.ConnectionState != NatsConnectionState.Open)
        {
            return;
        }

        try
        {
            await nats.PublishAsync(_subject, ProtocolJson.Serialize(draft), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: cancellationToken);
        }
        catch (NatsException ex)
        {
            logger.LogDebug(ex, "Could not show what the agent of task {TaskId} is writing.", draft.TaskId);
        }
    }
}
