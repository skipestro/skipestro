using System.Security.Cryptography;
using System.Text;
using Dapper;
using Skipestro.Forges;
using Skipestro.Master.Tasks;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Forges;

/// <summary>What was written on a task's pull requests, oldest first; <paramref name="Error"/> says what could not be read.</summary>
public sealed record TaskCommentsView(IReadOnlyList<TaskCommentView> Comments, string? Error = null);

/// <summary>A comment as a person chooses it for a message to the agent.</summary>
/// <param name="Repository">The repository of its pull request.</param>
/// <param name="Id">What to ask for it by. It holds what the comment said, so an edited one is another.</param>
/// <param name="PullNumber">The pull request.</param>
/// <param name="Author">Who wrote it; empty if the account is gone.</param>
/// <param name="At">When.</param>
/// <param name="Path">The file it is on, or null.</param>
/// <param name="Line">The line it is on, or null.</param>
/// <param name="Text">What it says.</param>
/// <param name="MayWrite">Whether the author may write to the repository, or null if the forge does not tell.</param>
/// <param name="Sent">Whether the task's session was given it.</param>
/// <param name="ByItself">Whether it belongs to a review that asks for changes, which the agent is given without a person's doing.</param>
public sealed record TaskCommentView(
    string Repository,
    string Id,
    long PullNumber,
    string Author,
    DateTimeOffset At,
    string? Path,
    long? Line,
    string Text,
    bool? MayWrite,
    bool Sent,
    bool ByItself);

/// <summary>Names a comment of <see cref="TaskCommentView"/>.</summary>
public sealed record CommentReference(string? Repository, string? Id);

/// <summary>The comments on a task's pull requests, for a person to pass on to its agent.</summary>
public sealed class TaskComments(SqliteDatabase database, IForgeRegistry forges)
{
    /// <summary>All comments but Skipestro's own; null without such a task. A forge that fails leaves out its own only.</summary>
    public async Task<TaskCommentsView?> GetAsync(string id, CancellationToken cancellationToken)
    {
        List<PullRow> pulls;
        IReadOnlyDictionary<(string Repository, long ReviewId), string> reviews;
        HashSet<(string?, string?)> sent;
        string? end;
        await using (var connection = await database.OpenAsync(cancellationToken))
        {
            if (await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tasks WHERE id = @id", new { id }) == 0)
            {
                return null;
            }

            pulls = (await connection.QueryAsync<PullRow>(
                "SELECT repository AS Repository, pr_number AS Number FROM task_changes WHERE task_id = @id AND pr_number IS NOT NULL ORDER BY repository",
                new { id })).ToList();
            reviews = await SessionReviews.OfLastSessionAsync(connection, id);
            sent = (await PersonMessages.CommentsOfSessionAsync(connection, id)).Select(c => ((string?)c.Repository, (string?)c.Id)).ToHashSet();
            end = await connection.QuerySingleAsync<string?>("SELECT error FROM tasks WHERE id = @id", new { id });
        }

        var found = new List<TaskCommentView>();
        var errors = new List<string>();
        foreach (var pull in pulls)
        {
            if (forges.Find(pull.Repository) is not { } repository)
            {
                continue;
            }

            try
            {
                foreach (var comment in await repository.Forge.GetCommentsAsync(repository.Project, pull.Number, cancellationToken))
                {
                    if (TaskReview.IsOwnComment(comment.Body, end))
                    {
                        continue;
                    }

                    var name = $"{comment.Id}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(comment.Body)))[..12]}";
                    found.Add(new TaskCommentView(
                        pull.Repository,
                        name,
                        pull.Number,
                        comment.Author,
                        comment.At,
                        comment.Path,
                        comment.Line,
                        comment.Body.Trim(),
                        comment.MayWrite,
                        sent.Contains((pull.Repository, name)) || (comment.ReviewId is { } review && reviews.ContainsKey((pull.Repository, review))),
                        comment.Asked));
                }
            }
            catch (ForgeException ex)
            {
                errors.Add($"The comments on the pull request in {pull.Repository} could not be read. {ex.Message}");
            }
        }

        return new TaskCommentsView([.. found.OrderBy(c => c.At)], errors.Count == 0 ? null : string.Join(' ', errors));
    }

    /// <summary>What the agent is told of the comments a person chose, below what the person wrote themselves.</summary>
    public static string Message(string text, IReadOnlyList<TaskCommentView> comments)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(comments);
        if (comments.Count == 0)
        {
            return text;
        }

        var several = comments.Select(c => c.Repository).Distinct().Count() > 1;
        var message = new StringBuilder(text.Length == 0 ? "Work in these comments on the pull request:" : $"{text}\n\nComments on the pull request that go with this:");
        foreach (var comment in comments)
        {
            message.Append("\n\n- ").Append(comment.Author.Length == 0 ? "Somebody" : comment.Author);
            if (several)
            {
                message.Append(" in ").Append(comment.Repository);
            }

            if (comment.Path is not null)
            {
                message.Append(" on ").Append(comment.Path);
                if (comment.Line is { } line)
                {
                    message.Append(':').Append(line);
                }
            }

            message.Append(": ").Append(comment.Text);
        }

        return message.ToString();
    }

    private sealed class PullRow
    {
        public string Repository { get; init; } = "";
        public long Number { get; init; }
    }
}
