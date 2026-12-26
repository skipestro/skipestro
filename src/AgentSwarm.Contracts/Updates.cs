namespace AgentSwarm.Contracts;

/// <summary>
/// Asked by a worker every few seconds on <see cref="Subjects.Update"/>: is there a version to change to? It stands apart
/// from the registration and from <see cref="Protocol.Version"/>, as a worker the master refuses for its protocol is the one
/// that needs the answer most. So neither this record nor <see cref="UpdateReply"/> may change in a way an older node does not
/// understand: add optional members only.
/// </summary>
/// <param name="FailedVersion">The version whose last installation failed, after which the worker went back.</param>
/// <param name="FailedAt">When it did, which tells one failure from the next.</param>
/// <param name="Error">What was wrong with it.</param>
public sealed record UpdateRequest(
    string WorkerId, string Version, string? FailedVersion = null, DateTimeOffset? FailedAt = null, string? Error = null);

/// <summary>
/// The version the worker is to change to now, or null for none. With <paramref name="Now"/> a person asked for it: the
/// worker does not wait for its running task, which goes on afterwards, and tries a version again that failed before.
/// </summary>
public sealed record UpdateReply(string? Version, bool Now = false);
