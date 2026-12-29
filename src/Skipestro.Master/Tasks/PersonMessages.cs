using System.Data;
using System.Text.Json;
using Dapper;

namespace Skipestro.Master.Tasks;

/// <summary>What a person wrote to a task's agent. Whoever sends it names it. With comments of others, <paramref name="Parts"/> tells them from the person's own words.</summary>
public sealed record PersonMessage(string Id, string Text, MessageParts? Parts = null)
{
    public static PersonMessage New(string text) => new(Guid.NewGuid().ToString("N"), text);
}

/// <summary>What of a message its sender wrote, which may be nothing, and the comments on pull requests that go with it.</summary>
public sealed record MessageParts(string Text, IReadOnlyList<SentComment> Comments);

/// <summary>A comment on a pull request as an agent was given it, by the repository and id of <see cref="Forges.TaskCommentView"/>.</summary>
public sealed record SentComment(string Repository, string Id, string Author, string Text);

/// <summary>
/// The messages of people in a task's log. One is unread until its worker says that the agent took it up or, for one given with
/// the prompt of a session, until that session starts. What a run leaves unread is given with the next one.
/// </summary>
internal static class PersonMessages
{
    /// <summary>Adds a message; false if it is there already.</summary>
    public static async Task<bool> AddAsync(IDbTransaction transaction, string taskId, PersonMessage message, bool withPrompt, DateTimeOffset at) =>
        await transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO task_events (task_id, message_id, kind, summary, text, occurred_at, with_prompt, parts)
            VALUES (@taskId, @Id, @kind, @summary, @text, @at, @withPrompt, @parts)
            ON CONFLICT DO NOTHING
            """,
            new
            {
                taskId,
                message.Id,
                kind = TaskEvents.PersonMessage,
                summary = message.Text.Length > TaskEvents.MaxSummaryLength ? message.Text[..TaskEvents.MaxSummaryLength] : message.Text,
                text = message.Text.Length > TaskEvents.MaxSummaryLength ? message.Text : null,
                at = at.ToString("O"),
                withPrompt,
                parts = message.Parts is null ? null : JsonSerializer.Serialize(message.Parts),
            },
            transaction) > 0;

    /// <summary>The unread messages, for the prompt of the run about to begin; null if there are none.</summary>
    public static async Task<string?> GiveWithPromptAsync(IDbTransaction transaction, string taskId)
    {
        var texts = (await transaction.Connection!.QueryAsync<string>(
            """
            SELECT COALESCE(text, summary) FROM task_events
            WHERE task_id = @taskId AND kind = @kind AND read_at IS NULL AND with_prompt = 0 ORDER BY id
            """,
            new { taskId, kind = TaskEvents.PersonMessage },
            transaction)).ToList();
        if (texts.Count == 0)
        {
            return null;
        }

        await transaction.Connection!.ExecuteAsync(
            "UPDATE task_events SET with_prompt = 1 WHERE task_id = @taskId AND kind = @kind AND read_at IS NULL",
            new { taskId, kind = TaskEvents.PersonMessage },
            transaction);
        return string.Join("\n\n", texts);
    }

    /// <summary>The comments the task's last session was given, or will be once it reads what waits for it.</summary>
    public static async Task<IEnumerable<SentComment>> CommentsOfSessionAsync(IDbConnection connection, string taskId) =>
        (await connection.QueryAsync<string>(
            """
            SELECT parts FROM task_events
            WHERE task_id = @taskId AND kind = @kind AND parts IS NOT NULL
              AND (read_at IS NULL OR read_at >= COALESCE((SELECT MAX(started_at) FROM task_sessions WHERE task_id = @taskId), ''))
            """,
            new { taskId, kind = TaskEvents.PersonMessage })).SelectMany(parts => PartsOf(parts)!.Comments);

    public static MessageParts? PartsOf(string? parts) => parts is null ? null : JsonSerializer.Deserialize<MessageParts>(parts);

    /// <summary>How many characters of the task's messages no agent has read.</summary>
    public static Task<long> UnreadLengthAsync(IDbConnection connection, string taskId) =>
        connection.ExecuteScalarAsync<long>(
            "SELECT COALESCE(SUM(LENGTH(COALESCE(text, summary))), 0) FROM task_events WHERE task_id = @taskId AND kind = @kind AND read_at IS NULL",
            new { taskId, kind = TaskEvents.PersonMessage });

    public static Task MarkReadAsync(IDbTransaction transaction, string taskId, string messageId, DateTimeOffset at) =>
        transaction.Connection!.ExecuteAsync(
            "UPDATE task_events SET read_at = @at WHERE task_id = @taskId AND kind = @kind AND message_id = @messageId AND read_at IS NULL",
            new { taskId, messageId, kind = TaskEvents.PersonMessage, at = at.ToString("O") },
            transaction);

    /// <summary>Marks what was given with a prompt as read, now that a session has started with it.</summary>
    public static Task MarkPromptReadAsync(IDbTransaction transaction, string taskId, DateTimeOffset at) =>
        transaction.Connection!.ExecuteAsync(
            "UPDATE task_events SET read_at = @at WHERE task_id = @taskId AND kind = @kind AND with_prompt = 1 AND read_at IS NULL",
            new { taskId, kind = TaskEvents.PersonMessage, at = at.ToString("O") },
            transaction);
}
