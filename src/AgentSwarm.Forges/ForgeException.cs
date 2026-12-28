namespace AgentSwarm.Forges;

/// <summary>
/// A forge that could not do what it was asked: unreachable, too slow, or answering with an error. Adapters turn every
/// failure of their API into this one, whatever client they use, so that callers need to know no other.
/// </summary>
public sealed class ForgeException : Exception
{
    public ForgeException()
    {
    }

    public ForgeException(string message)
        : base(message)
    {
    }

    public ForgeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The forge can be reached but will not do it, and asking again changes nothing until a person has changed something.</summary>
    public bool Refused { get; init; }

    /// <summary>How long the forge asked to be left alone, or null if it did not say.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
