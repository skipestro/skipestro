using AgentSwarm.Messaging.Sqlite;

namespace AgentSwarm.Worker;

/// <summary>The worker's own tables; the messaging tables come from the shared schema.</summary>
internal static class WorkerSchema
{
    public static IReadOnlyList<Migration> Migrations { get; } =
    [
        new(
            10,
            "local tasks",
            """
            CREATE TABLE local_tasks (
                task_id     TEXT PRIMARY KEY,
                repository  TEXT NOT NULL,
                title       TEXT NOT NULL,
                description TEXT NOT NULL,
                status      TEXT NOT NULL,
                session_id  TEXT,
                workspace   TEXT,
                branch      TEXT,
                created_at  TEXT NOT NULL,
                updated_at  TEXT NOT NULL
            );
            CREATE INDEX local_tasks_status ON local_tasks (status, created_at);
            """),
    ];
}

/// <summary>States of a task on the worker.</summary>
internal static class LocalTaskStatus
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Finished = "Finished";
}
