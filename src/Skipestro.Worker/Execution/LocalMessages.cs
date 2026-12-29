using System.Data;
using Dapper;
using Skipestro.Contracts;
using Skipestro.Worker.Agents;

namespace Skipestro.Worker.Execution;

/// <summary>
/// What people wrote to the agents of this worker's tasks and they have not taken up. A message is dropped with its run:
/// the master, which was not told that it was read, gives it again.
/// </summary>
internal static class LocalMessages
{
    public static Task AddAsync(IDbTransaction transaction, TellAgent message) =>
        transaction.Connection!.ExecuteAsync(
            "INSERT OR IGNORE INTO local_messages (task_id, message_id, assignment, text) VALUES (@TaskId, @MessageId, @Assignment, @Text)",
            message,
            transaction);

    /// <summary>The messages for a run, oldest first.</summary>
    public static async Task<IReadOnlyList<PersonMessage>> ListAsync(IDbConnection connection, string taskId, int assignment) =>
        (await connection.QueryAsync<(string Id, string Text)>(
            "SELECT message_id, text FROM local_messages WHERE task_id = @taskId AND assignment = @assignment ORDER BY id",
            new { taskId, assignment })).Select(m => new PersonMessage(m.Id, AsMessage(m.Text))).ToList();

    /// <summary>Removes a message the agent has read; false if it was not there any more.</summary>
    public static async Task<bool> RemoveAsync(IDbTransaction transaction, string taskId, string messageId) =>
        await transaction.Connection!.ExecuteAsync(
            "DELETE FROM local_messages WHERE task_id = @taskId AND message_id = @messageId",
            new { taskId, messageId },
            transaction) > 0;

    /// <summary>Drops the messages of a task, or only those for assignments before the given one.</summary>
    public static Task DropAsync(IDbTransaction transaction, string taskId, int before = int.MaxValue) =>
        transaction.Connection!.ExecuteAsync(
            "DELETE FROM local_messages WHERE task_id = @taskId AND assignment < @before",
            new { taskId, before },
            transaction);

    /// <summary>The text as the agent is to have it: one that begins like a command of the agent's own, such as /clear, would be carried out as that.</summary>
    private static string AsMessage(string text) => text.TrimStart() is ['/' or '!' or '#', ..] ? "Message: " + text : text;
}
