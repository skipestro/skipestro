namespace AgentSwarm.Messaging;

/// <summary>
/// Publishes one stored message and returns once the broker has persisted it.
/// </summary>
public interface IMessagePublisher
{
    /// <param name="subject">Subject to publish to.</param>
    /// <param name="messageId">Id used by the broker to drop duplicate publishes.</param>
    /// <param name="body">Serialized envelope.</param>
    /// <param name="cancellationToken">Stops waiting for the broker.</param>
    Task PublishAsync(string subject, Guid messageId, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}
