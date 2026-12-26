using AgentSwarm.Contracts;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Updates;

/// <summary>
/// Tells every worker that is behind the master's version to change to it. From then on it is given no tasks until it is
/// back, or has failed and works on as it was.
/// </summary>
public sealed class WorkerUpdates(SqliteDatabase database, WorkerRelease release)
{
    public async Task<UpdateReply> AnswerAsync(UpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var nothing = new UpdateReply(null);
        if (release.Version is not { } wanted || !Subjects.IsValidToken(request.WorkerId))
        {
            return nothing;
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!SemVersion.IsOlder(request.Version, wanted))
        {
            await connection.ExecuteAsync("DELETE FROM worker_updates WHERE worker_id = @WorkerId", new { request.WorkerId }, transaction);
            await transaction.CommitAsync(cancellationToken);
            return nothing;
        }

        var row = await connection.QueryFirstOrDefaultAsync<UpdateRow>(
            """
            SELECT forced AS Forced, failed_at AS FailedAt, error AS Error
            FROM worker_updates WHERE worker_id = @WorkerId AND version = @wanted
            """,
            new { request.WorkerId, wanted },
            transaction) ?? new UpdateRow();

        // Heard of already, a failure says nothing new: a person may have asked for another try since.
        var failedAt = SemVersion.AreSame(request.FailedVersion, wanted) ? request.FailedAt?.ToString("O") : null;
        if (failedAt is not null && failedAt != row.FailedAt)
        {
            row = new UpdateRow { FailedAt = failedAt, Error = request.Error ?? "It did not start." };
        }

        await connection.ExecuteAsync(
            """
            INSERT INTO worker_updates (worker_id, version, forced, failed_at, error)
            VALUES (@WorkerId, @wanted, @Forced, @FailedAt, @Error)
            ON CONFLICT (worker_id) DO UPDATE SET
                version = excluded.version, forced = excluded.forced, failed_at = excluded.failed_at, error = excluded.error
            """,
            new { request.WorkerId, wanted, row.Forced, row.FailedAt, row.Error },
            transaction);
        await transaction.CommitAsync(cancellationToken);
        return row.Error is null ? new UpdateReply(wanted, row.Forced) : nothing;
    }

    /// <summary>
    /// A person's word to change a worker's version at once: in the middle of a task or after a failure.
    /// Returns false if it has nothing to change to or does not ask for updates.
    /// </summary>
    public async Task<bool> ForceAsync(string workerId, CancellationToken cancellationToken)
    {
        if (release.Version is not { } wanted)
        {
            return false;
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(
            "UPDATE worker_updates SET version = @wanted, forced = 1, error = NULL WHERE worker_id = @workerId",
            new { workerId, wanted }) > 0;
    }

    /// <summary>Forgets what was planned for another version than the one there is now.</summary>
    public async Task ForgetOthersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(
            "DELETE FROM worker_updates WHERE @wanted IS NULL OR version <> @wanted", new { wanted = release.Version });
    }

    private sealed class UpdateRow
    {
        public bool Forced { get; init; }
        public string? FailedAt { get; init; }
        public string? Error { get; init; }
    }
}

/// <summary>
/// A worker's change to another version: on its way, or failed with <paramref name="Error"/>. <paramref name="Now"/> if it
/// does not wait for the worker's task.
/// </summary>
public sealed record WorkerUpdateView(string Version, bool Now, string? Error);
