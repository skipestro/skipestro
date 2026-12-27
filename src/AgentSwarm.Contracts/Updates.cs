namespace AgentSwarm.Contracts;

/// <summary>
/// Asked on <see cref="Subjects.Check(string)"/> by a version of the worker that is only being tried: would the master take it in? It
/// is answered with a <see cref="RegisterReply"/> and leaves no trace, unlike a registration, which would settle the tasks
/// of the worker that is running.
/// </summary>
public sealed record CheckRequest(string WorkerId, int ProtocolVersion, string Version);
