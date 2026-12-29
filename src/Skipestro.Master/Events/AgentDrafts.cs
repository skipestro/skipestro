using System.Collections.Concurrent;
using Skipestro.Contracts;

namespace Skipestro.Master.Events;

/// <summary>
/// What agents are writing just now, kept in memory only. There is one for each worker, as a worker runs one task at a time, so that
/// none can fill the memory with drafts for tasks it does not have.
/// </summary>
public sealed class AgentDrafts
{
    private readonly ConcurrentDictionary<string, (MessageDraft? Draft, string? Finished)> _byWorker = new(StringComparer.Ordinal);

    /// <summary>Notes a draft, unless its message has come whole already: the two take different ways and may overtake each other.</summary>
    public void Set(string workerId, MessageDraft draft) =>
        _byWorker.AddOrUpdate(workerId, (draft, null), (_, known) => known.Finished == draft.MessageId ? known : (draft, known.Finished));

    /// <summary>Drops the draft of a message that has come whole.</summary>
    public void Finish(string workerId, string messageId) =>
        _byWorker.AddOrUpdate(workerId, (null, messageId), (_, known) => (known.Draft?.MessageId == messageId ? null : known.Draft, messageId));

    /// <summary>What the worker's agent is writing for that assignment of the task, or null.</summary>
    public MessageDraft? Find(string workerId, string taskId, int assignment) =>
        _byWorker.TryGetValue(workerId, out var known) && known.Draft is { } draft && draft.TaskId == taskId && draft.Assignment == assignment ? draft : null;
}
