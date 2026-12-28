using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwarm.Forges;
using Dapper;

namespace AgentSwarm.Master.Forges;

/// <summary>A review as a session was given it: which one, and a hash of what it said.</summary>
public sealed record GivenReview(string Repository, long ReviewId, string ContentHash)
{
    public static GivenReview Of(string repository, ChangesRequested review)
    {
        ArgumentNullException.ThrowIfNull(review);

        // Without the lines: a forge may count them anew after a push, which would give the session its own review back forever.
        var said = JsonSerializer.SerializeToUtf8Bytes(new
        {
            review.Body,
            Comments = review.Comments.OrderBy(c => c.Id).Select(c => new { c.Id, c.Path, c.Body }),
        });
        return new GivenReview(repository, review.ReviewId, Convert.ToHexStringLower(SHA256.HashData(said)));
    }
}

/// <summary>
/// The reviews each session was given, by id and what they said. A session of its own knows none of them, so that it is given
/// them all; an id alone would not tell a review that was edited since.
/// </summary>
internal static class SessionReviews
{
    /// <summary>What the task's last session was given: the hash by repository and review.</summary>
    public static async Task<IReadOnlyDictionary<(string Repository, long ReviewId), string>> OfLastSessionAsync(IDbConnection connection, string taskId) =>
        (await connection.QueryAsync<(string Repository, long ReviewId, string Hash)>(
            """
            SELECT r.repository, r.review_id, r.content_hash FROM session_reviews r
            JOIN tasks t ON t.id = r.task_id AND t.assignment = r.session
            WHERE t.id = @taskId
            """,
            new { taskId })).ToDictionary(r => (r.Repository, r.ReviewId), r => r.Hash);

    /// <summary>Records what a session is given; its number may be that of one the scheduler has yet to start.</summary>
    public static Task AddAsync(IDbTransaction transaction, string taskId, long session, IEnumerable<GivenReview> reviews) =>
        transaction.Connection!.ExecuteAsync(
            """
            INSERT INTO session_reviews (task_id, session, repository, review_id, content_hash)
            VALUES (@taskId, @session, @Repository, @ReviewId, @ContentHash)
            ON CONFLICT (task_id, session, repository, review_id) DO UPDATE SET content_hash = excluded.content_hash
            """,
            reviews.Select(r => new { taskId, session, r.Repository, r.ReviewId, r.ContentHash }),
            transaction);
}
