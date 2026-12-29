using Skipestro.Messaging.Sqlite;

namespace Skipestro.Worker;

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
        new(
            11,
            "tasks over several remote repositories",
            """
            DROP TABLE local_tasks;
            CREATE TABLE local_tasks (
                task_id      TEXT PRIMARY KEY,
                repositories TEXT NOT NULL,
                title        TEXT NOT NULL,
                description  TEXT NOT NULL,
                status       TEXT NOT NULL,
                session_id   TEXT,
                next_message TEXT,
                created_at   TEXT NOT NULL,
                updated_at   TEXT NOT NULL
            );
            CREATE INDEX local_tasks_status ON local_tasks (status, created_at);
            """),
        new(
            12,
            "repository hooks that ran",
            """
            CREATE TABLE provisioned_hooks (
                repository TEXT NOT NULL,
                hook       TEXT NOT NULL,
                hash       TEXT NOT NULL,
                ran_at     TEXT NOT NULL,
                PRIMARY KEY (repository, hook)
            );
            """),
        new(
            13,
            "the model a task runs on",
            """
            ALTER TABLE local_tasks ADD COLUMN model TEXT;
            """),
        new(
            14,
            "assignment numbers and releases waiting for a stop",
            """
            -- The master's assignment number, put on every event of the task. A release that arrives while the
            -- run is still being stopped is kept in release_pending, and the run's end then releases instead of finishing.
            ALTER TABLE local_tasks ADD COLUMN assignment INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE local_tasks ADD COLUMN release_pending INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            15,
            "a newer assignment waiting for the run to stop",
            """
            -- The AssignTask (JSON) of a newer assignment that arrived during a run; it starts when the run ends.
            ALTER TABLE local_tasks ADD COLUMN replacement TEXT;
            """),
        new(
            16,
            "the agent of a task",
            """
            -- Until now every session was one of Claude Code.
            ALTER TABLE local_tasks ADD COLUMN agent TEXT NOT NULL DEFAULT 'claude';
            """),
        new(
            17,
            "the workspace of a task",
            """
            -- Null for a task on one repository alone, and for any from before.
            ALTER TABLE local_tasks ADD COLUMN workspace TEXT;
            """),
        new(
            18,
            "messages for the agent",
            """
            -- What a person wrote to the agent of a task and it has not taken up yet, in the order it came.
            CREATE TABLE local_messages (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id    TEXT NOT NULL,
                message_id TEXT NOT NULL,
                assignment INTEGER NOT NULL,
                text       TEXT NOT NULL,
                UNIQUE (task_id, message_id)
            );
            """),
    ];
}

/// <summary>States of a task on the worker.</summary>
internal static class LocalTaskStatus
{
    public const string Pending = "Pending";
    public const string Running = "Running";

    /// <summary>The master asked to stop the run; the executor is cancelling the session.</summary>
    public const string Stopping = "Stopping";

    /// <summary>The run ended; the working copy is kept for a follow-up until the master releases it.</summary>
    public const string Finished = "Finished";

    /// <summary>The master released the task; its working copy is being removed.</summary>
    public const string Releasing = "Releasing";
}
