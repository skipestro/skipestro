using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging.Releases;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Updates;

/// <summary>How far a worker's change to another version has come.</summary>
public enum UpdateState
{
    /// <summary>The version is fetched and tried on the worker's machine; the worker works on.</summary>
    Preparing,

    /// <summary>The version is ready; the worker is given no more tasks and finishes the one it has.</summary>
    Draining,

    /// <summary>The worker is closed and started as the new version, until that registers.</summary>
    Switching,
}

/// <summary>
/// The changes of workers to the master's version, a row per worker. A step is written before it is taken, so the master
/// goes on from the row after a restart. One that failed stays at its step until a person asks for another try or the
/// master has another version.
/// </summary>
public sealed class WorkerUpdates(SqliteDatabase database, WorkerRelease release)
{
    /// <summary>
    /// Settles what is done, plans a change for every worker the master runs that is behind, and returns the changes to go
    /// on with.
    /// </summary>
    public async Task<IReadOnlyList<PlannedUpdate>> PlanAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var workers = await connection.QueryAsync<Row>(
            """
            SELECT w.id AS WorkerId, w.version AS Current, COALESCE(t.runs, 0) AS Runs,
                   u.version AS Version, u.state AS State, u.switched AS Switched, u.error AS Error
            FROM workers w
            LEFT JOIN tunnels t ON t.name = w.id
            LEFT JOIN worker_updates u ON u.worker_id = w.id
            ORDER BY w.id
            """,
            transaction: transaction);
        var wanted = release.Version;
        var going = new List<PlannedUpdate>();
        foreach (var worker in workers)
        {
            var (version, state, error) = (worker.Version, worker.State, worker.Error);
            var done = version is not null && !SemVersion.IsOlder(worker.Current, version);
            var dropped = version is not null && worker.Switched != 1 && (worker.Runs == 0 || version != wanted);
            if (done || dropped)
            {
                await connection.ExecuteAsync("DELETE FROM worker_updates WHERE worker_id = @WorkerId", new { worker.WorkerId }, transaction);
                version = null;
            }

            // One that is closed for a version there is no more cannot go back to its own either: on to the present one.
            if (wanted is not null && (version is null ? worker.Runs == 1 && SemVersion.IsOlder(worker.Current, wanted) : version != wanted))
            {
                await connection.ExecuteAsync(
                    """
                    INSERT INTO worker_updates (worker_id, version, state) VALUES (@WorkerId, @wanted, @preparing)
                    ON CONFLICT (worker_id) DO UPDATE SET version = excluded.version, state = excluded.state, error = NULL
                    """,
                    new { worker.WorkerId, wanted, preparing = nameof(UpdateState.Preparing) },
                    transaction);
                (version, state, error) = (wanted, nameof(UpdateState.Preparing), null);
            }

            if (version is not null && error is null && worker.Runs == 1)
            {
                going.Add(new PlannedUpdate(worker.WorkerId, worker.Current!.Split('+')[0], version, Enum.Parse<UpdateState>(state!)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return going;
    }

    /// <summary>The version is ready: the worker is given no tasks from now on.</summary>
    public Task DrainAsync(PlannedUpdate update, CancellationToken cancellationToken) =>
        ExecuteAsync("UPDATE worker_updates SET state = 'Draining' WHERE worker_id = @WorkerId AND version = @Version AND state = 'Preparing'", update, cancellationToken);

    /// <summary>
    /// Lets the change begin unless the worker still has a task that nobody said to interrupt. Looked up and written at
    /// once, as a task may be continued on the worker meanwhile.
    /// </summary>
    public async Task<bool> BeginSwitchAsync(PlannedUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(
            """
            UPDATE worker_updates SET state = 'Switching', switched = 1
            WHERE worker_id = @WorkerId AND version = @Version AND state = 'Draining' AND error IS NULL
                  AND (forced = 1 OR switched = 1
                       OR NOT EXISTS (SELECT 1 FROM tasks t JOIN task_sessions s ON s.task_id = t.id AND s.ended_at IS NULL
                                       WHERE s.worker_id = @WorkerId AND t.status IN @occupying))
            """,
            new { update.WorkerId, update.Version, occupying = SwarmTaskStatus.OccupyingWorker }) > 0;
    }

    /// <summary>Leaves the change to a person.</summary>
    /// <param name="unchanged">The worker goes on as it was, although it was to be closed already.</param>
    public Task FailAsync(PlannedUpdate update, string error, bool unchanged, CancellationToken cancellationToken) =>
        ExecuteAsync(
            unchanged
                ? "UPDATE worker_updates SET error = @error, state = 'Draining', switched = 0, forced = 0 WHERE worker_id = @WorkerId AND version = @Version"
                : "UPDATE worker_updates SET error = @error WHERE worker_id = @WorkerId AND version = @Version",
            update,
            cancellationToken,
            error);

    /// <summary>
    /// A person's word to go on: after a failure with another try, and otherwise without waiting for the worker's task,
    /// which goes on afterwards. Returns false if the worker changes to nothing.
    /// </summary>
    public async Task<bool> HurryAsync(string workerId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(
            "UPDATE worker_updates SET forced = CASE WHEN error IS NULL THEN 1 ELSE forced END, error = NULL WHERE worker_id = @workerId",
            new { workerId }) > 0;
    }

    private async Task ExecuteAsync(string sql, PlannedUpdate update, CancellationToken cancellationToken, string? error = null)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(sql, new { update.WorkerId, update.Version, error });
    }

    private sealed class Row
    {
        public string WorkerId { get; init; } = "";
        public string? Current { get; init; }
        public long Runs { get; init; }
        public string? Version { get; init; }
        public string? State { get; init; }
        public long? Switched { get; init; }
        public string? Error { get; init; }
    }
}

/// <summary>A change to go on with: from which version, to which, and at which step it is.</summary>
public sealed record PlannedUpdate(string WorkerId, string Current, string Version, UpdateState State);

/// <summary>
/// A worker's change to another version: under way, or failed at that step with <paramref name="Error"/>.
/// </summary>
/// <param name="Now">It does not wait for the worker's task.</param>
/// <param name="Down">The worker was closed for it, and only the new version may start again.</param>
public sealed record WorkerUpdateView(string Version, UpdateState State, bool Now, bool Down, string? Error);
