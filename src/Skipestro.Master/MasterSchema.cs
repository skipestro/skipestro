using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master;

/// <summary>The master's own tables; the messaging tables come from the shared schema.</summary>
internal static class MasterSchema
{
    public static IReadOnlyList<Migration> Migrations { get; } =
    [
        new(
            10,
            "tasks and workers",
            """
            CREATE TABLE workers (
                id               TEXT PRIMARY KEY,
                protocol_version INTEGER NOT NULL,
                slots            INTEGER NOT NULL,
                repositories     TEXT NOT NULL,
                registered_at    TEXT NOT NULL
            );

            CREATE TABLE tasks (
                id            TEXT PRIMARY KEY,
                repository    TEXT NOT NULL,
                title         TEXT NOT NULL,
                description   TEXT NOT NULL,
                status        TEXT NOT NULL,
                worker_id     TEXT REFERENCES workers (id),
                session_id    TEXT,
                branch        TEXT,
                commit_sha    TEXT,
                turns         INTEGER,
                cost_usd      TEXT,
                input_tokens  INTEGER,
                output_tokens INTEGER,
                error         TEXT,
                created_at    TEXT NOT NULL,
                updated_at    TEXT NOT NULL
            );
            CREATE INDEX tasks_status ON tasks (status, created_at);

            CREATE TABLE task_events (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id     TEXT NOT NULL REFERENCES tasks (id),
                message_id  TEXT NOT NULL,
                kind        TEXT NOT NULL,
                summary     TEXT,
                occurred_at TEXT NOT NULL
            );
            CREATE INDEX task_events_task ON task_events (task_id, id);
            """),
        new(
            11,
            "changes per repository",
            """
            CREATE TABLE task_changes (
                task_id    TEXT NOT NULL REFERENCES tasks (id),
                repository TEXT NOT NULL,
                branch     TEXT NOT NULL,
                commit_sha TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (task_id, repository)
            );
            ALTER TABLE tasks DROP COLUMN branch;
            ALTER TABLE tasks DROP COLUMN commit_sha;
            """),
        new(
            12,
            "issues and pull requests",
            """
            ALTER TABLE tasks ADD COLUMN issue_number INTEGER;
            ALTER TABLE tasks ADD COLUMN issue_url TEXT;
            ALTER TABLE tasks ADD COLUMN issue_label TEXT;
            ALTER TABLE tasks ADD COLUMN review_cursor INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE tasks ADD COLUMN pending_message TEXT;
            CREATE UNIQUE INDEX tasks_issue ON tasks (repository, issue_number) WHERE issue_number IS NOT NULL;
            ALTER TABLE task_changes ADD COLUMN pr_number INTEGER;
            ALTER TABLE task_changes ADD COLUMN pr_url TEXT;
            """),
        new(
            13,
            "workspaces",
            """
            ALTER TABLE tasks ADD COLUMN workspace TEXT;
            CREATE TABLE task_repositories (
                task_id     TEXT NOT NULL REFERENCES tasks (id),
                repository  TEXT NOT NULL,
                path        TEXT NOT NULL,
                base_branch TEXT,
                PRIMARY KEY (task_id, repository)
            );
            INSERT INTO task_repositories (task_id, repository, path) SELECT id, repository, '' FROM tasks;
            """),
        new(
            14,
            "pull request descriptions",
            """
            ALTER TABLE task_changes ADD COLUMN pr_body TEXT;
            """),
        new(
            15,
            "issues reported on by comments",
            """
            ALTER TABLE tasks RENAME COLUMN issue_label TO issue_reported;
            UPDATE tasks SET issue_reported = CASE issue_reported
                WHEN 'agent:in-progress' THEN 'in-progress'
                WHEN 'agent:review' THEN 'review'
                WHEN 'agent:failed' THEN 'failed'
                WHEN '' THEN CASE status WHEN 'Done' THEN 'done' WHEN 'Cancelled' THEN 'cancelled' END
                ELSE issue_reported END;
            """),
        new(
            16,
            "how workers sign in to Claude",
            """
            ALTER TABLE workers ADD COLUMN agent_auth TEXT NOT NULL DEFAULT 'None';
            """),
        new(
            17,
            "the model a task runs on",
            """
            ALTER TABLE tasks ADD COLUMN model TEXT;
            """),
        new(
            18,
            "stopping tasks",
            """
            ALTER TABLE tasks ADD COLUMN stop_pending INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            19,
            "workers run one task at a time",
            """
            ALTER TABLE workers DROP COLUMN slots;
            """),
        new(
            20,
            "worker heartbeats",
            """
            ALTER TABLE workers ADD COLUMN last_seen_at TEXT;
            """),
        new(
            21,
            "token usage of every model response",
            """
            CREATE TABLE message_usage (
                task_id               TEXT NOT NULL REFERENCES tasks (id),
                message_id            TEXT NOT NULL,
                at                    TEXT NOT NULL,
                worker_id             TEXT,
                model                 TEXT,
                input_tokens          INTEGER NOT NULL,
                cache_creation_tokens INTEGER NOT NULL,
                cache_read_tokens     INTEGER NOT NULL,
                output_tokens         INTEGER NOT NULL,
                cost_micro_usd        INTEGER,
                PRIMARY KEY (task_id, message_id)
            );
            CREATE INDEX message_usage_at ON message_usage (at);

            -- What tasks ran up before: one row each, its input tokens not told apart by kind.
            INSERT INTO message_usage (task_id, message_id, at, worker_id, model, input_tokens,
                                       cache_creation_tokens, cache_read_tokens, output_tokens, cost_micro_usd)
            SELECT id, 'before-usage-by-message', updated_at, worker_id, model, COALESCE(input_tokens, 0), 0, 0,
                   COALESCE(output_tokens, 0), CAST(ROUND(CAST(cost_usd AS REAL) * 1000000) AS INTEGER)
            FROM tasks
            WHERE cost_usd IS NOT NULL OR input_tokens IS NOT NULL OR output_tokens IS NOT NULL;

            ALTER TABLE tasks DROP COLUMN cost_usd;
            ALTER TABLE tasks DROP COLUMN input_tokens;
            ALTER TABLE tasks DROP COLUMN output_tokens;
            """),
        new(
            22,
            "questions the agent asks a person",
            """
            CREATE TABLE task_questions (
                task_id      TEXT NOT NULL REFERENCES tasks (id),
                round        INTEGER NOT NULL,
                position     INTEGER NOT NULL,
                question_id  TEXT NOT NULL,
                question     TEXT NOT NULL,
                context      TEXT,
                multi_select INTEGER NOT NULL,
                options      TEXT NOT NULL,
                asked_at     TEXT NOT NULL,
                chosen       TEXT,
                note         TEXT,
                answered_at  TEXT,
                PRIMARY KEY (task_id, round, question_id)
            );
            """),
        new(
            23,
            "the version of each worker's build",
            """
            ALTER TABLE workers ADD COLUMN version TEXT;
            """),
        new(
            24,
            "token usage outlives its task",
            """
            -- A deleted task takes its events and decisions with it, but tokens spent stay spent: SQLite cannot
            -- drop the foreign key to tasks, so the table is made anew without it.
            CREATE TABLE message_usage_new (
                task_id               TEXT NOT NULL,
                message_id            TEXT NOT NULL,
                at                    TEXT NOT NULL,
                worker_id             TEXT,
                model                 TEXT,
                input_tokens          INTEGER NOT NULL,
                cache_creation_tokens INTEGER NOT NULL,
                cache_read_tokens     INTEGER NOT NULL,
                output_tokens         INTEGER NOT NULL,
                cost_micro_usd        INTEGER,
                PRIMARY KEY (task_id, message_id)
            );
            INSERT INTO message_usage_new (task_id, message_id, at, worker_id, model, input_tokens,
                                           cache_creation_tokens, cache_read_tokens, output_tokens, cost_micro_usd)
            SELECT task_id, message_id, at, worker_id, model, input_tokens,
                   cache_creation_tokens, cache_read_tokens, output_tokens, cost_micro_usd
            FROM message_usage;
            DROP TABLE message_usage;
            ALTER TABLE message_usage_new RENAME TO message_usage;
            CREATE INDEX message_usage_at ON message_usage (at);
            """),
        new(
            25,
            "task branch names",
            """
            -- The branch of each repository of a task, named when the task is created; or, while it has none,
            -- why the template gave none. Tasks from before had their branches named after their ids.
            ALTER TABLE task_repositories ADD COLUMN branch TEXT;
            ALTER TABLE task_repositories ADD COLUMN branch_reason TEXT;
            UPDATE task_repositories SET branch = 'agent/' || task_id;
            CREATE INDEX task_repositories_branch ON task_repositories (repository, branch COLLATE NOCASE);
            """),
        new(
            26,
            "questions that name a task branch",
            """
            -- What an answer decides: a choice the agent carries on with, or the name of a repository's task branch.
            ALTER TABLE task_questions ADD COLUMN kind TEXT NOT NULL DEFAULT 'choice';
            ALTER TABLE task_questions ADD COLUMN repository TEXT;
            """),
        new(
            27,
            "tasks ended by their forge",
            """
            -- How a task whose session is being stopped because of its issue or pull requests ends once the
            -- worker confirms the stop: its status (Done or Cancelled) and the reason.
            ALTER TABLE tasks ADD COLUMN end_status TEXT;
            ALTER TABLE tasks ADD COLUMN end_reason TEXT;
            """),
        new(
            28,
            "assignment numbers",
            """
            -- Grows each time the scheduler gives the task to a worker; events of an older assignment are ignored.
            ALTER TABLE tasks ADD COLUMN assignment INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            29,
            "drafts",
            """
            -- The workspace members a draft names, as JSON, until it is queued and task_repositories has them.
            ALTER TABLE tasks ADD COLUMN draft_members TEXT;
            """),
        new(
            30,
            "every task branch has a name",
            """
            -- Branches left without a name are the ones workers named after the task's id.
            UPDATE task_repositories SET branch = 'agent/' || task_id WHERE branch IS NULL;
            ALTER TABLE task_repositories DROP COLUMN branch_reason;
            """),
        new(
            31,
            "questions are asked in the agent's terminal",
            """
            -- A task that waited for answers keeps its session, which a person can continue.
            UPDATE tasks SET status = 'Stopped' WHERE status = 'AwaitingAnswer';
            UPDATE task_events SET kind = 'Continued' WHERE kind = 'Answered';
            DROP TABLE task_questions;
            """),
        new(
            32,
            "agents by name",
            """
            -- The agents a worker registered with, as JSON; it sends them again when it connects.
            ALTER TABLE workers ADD COLUMN agents TEXT NOT NULL DEFAULT '[]';
            ALTER TABLE workers DROP COLUMN agent_auth;

            -- The agent a task asks for, or the default one from its first assignment on: only it can resume its
            -- sessions. Until now that was Claude Code.
            ALTER TABLE tasks ADD COLUMN agent TEXT;
            UPDATE tasks SET agent = 'claude' WHERE status NOT IN ('Draft', 'Queued');
            """),
        new(
            33,
            "tunnels to workers' machines",
            """
            -- host_keys and ports are JSON arrays. The name is the worker's id, but the tunnel comes first: without it
            -- the worker cannot register.
            CREATE TABLE tunnels (
                name      TEXT PRIMARY KEY,
                target    TEXT NOT NULL,
                host_keys TEXT NOT NULL,
                ports     TEXT NOT NULL
            );
            """),
        new(
            34,
            "workers change their version",
            """
            -- A row per worker that changes to a version. With an error it failed at the step state names. switched is 1 once
            -- the worker was closed for it: its database may be the new version's since, so no older one may start on it.
            CREATE TABLE worker_updates (
                worker_id TEXT PRIMARY KEY,
                version   TEXT NOT NULL,
                state     TEXT NOT NULL,
                forced    INTEGER NOT NULL DEFAULT 0,
                switched  INTEGER NOT NULL DEFAULT 0,
                error     TEXT
            );
            """),
        new(
            35,
            "the master runs the workers",
            """
            -- 1 if the master is to keep the worker of that machine running.
            ALTER TABLE tunnels ADD COLUMN runs INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            36,
            "versions that began to work",
            """
            -- The versions of the master that got past the migrations. The updater reads it before it goes back to the
            -- last version: one that is here may have sent messages the older database would know nothing of.
            CREATE TABLE node_starts (
                version    TEXT PRIMARY KEY,
                started_at TEXT NOT NULL
            );
            """),
        new(
            37,
            "components of workers",
            """
            -- What a worker registered with, as JSON: its agents, tools and platform. It sends them again when it connects;
            -- until then one that is off keeps the agents it had.
            ALTER TABLE workers ADD COLUMN components TEXT NOT NULL DEFAULT '[]';
            UPDATE workers SET components = (
                SELECT json_group_array(json_object(
                    'Name', json_extract(value, '$.Name'), 'Kind', 'agent',
                    'Detail', json_extract(value, '$.SignIn'), 'Problem', json_extract(value, '$.Problem')))
                FROM json_each(workers.agents));
            ALTER TABLE workers DROP COLUMN agents;
            """),
        new(
            38,
            "icons of components",
            """
            -- Those the components of the workers name, by the hash of the SVG.
            CREATE TABLE component_icons (
                hash TEXT PRIMARY KEY,
                svg  TEXT NOT NULL
            );
            """),
        new(
            39,
            "tasks require components of their own",
            """
            -- Beyond what the catalog requires for the repositories, as a JSON array; null for nothing.
            ALTER TABLE tasks ADD COLUMN requires TEXT;
            """),
        new(
            40,
            "runs of tasks",
            """
            -- What each run of a task came to, written when its worker reports the result and never changed. The changes are
            -- a JSON array; the task's own row and task_changes have only what holds now.
            CREATE TABLE task_runs (
                task_id     TEXT NOT NULL REFERENCES tasks (id),
                number      INTEGER NOT NULL,
                worker_id   TEXT,
                agent       TEXT,
                model       TEXT,
                session_id  TEXT,
                outcome     TEXT NOT NULL,
                error       TEXT,
                report      TEXT,
                changes     TEXT NOT NULL,
                started_at  TEXT,
                finished_at TEXT NOT NULL,
                PRIMARY KEY (task_id, number)
            );
            """),
        new(
            41,
            "reviews read by pull request",
            """
            -- A task's pull requests may be on several forges, each numbering its reviews on its own.
            ALTER TABLE task_changes ADD COLUMN review_cursor INTEGER NOT NULL DEFAULT 0;
            UPDATE task_changes SET review_cursor = (SELECT t.review_cursor FROM tasks t WHERE t.id = task_changes.task_id);
            ALTER TABLE tasks DROP COLUMN review_cursor;
            """),
        new(
            42,
            "tasks on a repository or on a workspace",
            """
            -- An issue may ask for a task on another repository than its own, or on a workspace; tasks.repository is then
            -- the one at the top of the working copy.
            ALTER TABLE tasks ADD COLUMN issue_repository TEXT;
            UPDATE tasks SET issue_repository = repository WHERE issue_number IS NOT NULL;
            DROP INDEX tasks_issue;
            CREATE UNIQUE INDEX tasks_issue ON tasks (issue_repository, issue_number) WHERE issue_number IS NOT NULL;
            ALTER TABLE tasks DROP COLUMN draft_members;

            -- The workspaces a worker takes tasks on, as a JSON array; its repositories are those it takes tasks on alone.
            ALTER TABLE workers ADD COLUMN workspaces TEXT NOT NULL DEFAULT '[]';
            """),
        new(
            43,
            "the catalog",
            """
            -- token is encrypted for the account the master runs as.
            CREATE TABLE forges (
                name  TEXT PRIMARY KEY,
                type  TEXT NOT NULL,
                url   TEXT NOT NULL,
                token BLOB
            );
            CREATE TABLE repositories (
                name            TEXT PRIMARY KEY,
                url             TEXT NOT NULL,
                base_branch     TEXT NOT NULL,
                branch_template TEXT,
                forge           TEXT,
                project         TEXT,
                requires        TEXT NOT NULL DEFAULT '[]' -- JSON array
            );
            CREATE TABLE workspaces (
                name     TEXT PRIMARY KEY,
                root     TEXT NOT NULL,
                members  TEXT NOT NULL DEFAULT '{}', -- JSON object: a repository's name to its folder
                requires TEXT NOT NULL DEFAULT '[]'  -- JSON array
            );

            -- One row from when the catalog was first kept here; until then one in the settings is taken over.
            CREATE TABLE catalog_kept (since TEXT NOT NULL);
            """),
        new(
            44,
            "a worker's key for NATS",
            """
            -- The public half; without one NATS does not let the worker in where it asks for keys.
            ALTER TABLE tunnels ADD COLUMN nats_key TEXT;
            CREATE UNIQUE INDEX tunnels_nats_key ON tunnels (nats_key) WHERE nats_key IS NOT NULL;
            """),
        new(
            45,
            "sessions of tasks",
            """
            -- One for each assignment of a task to a worker, by its number, kept until the task is deleted. The worker may
            -- be gone from the swarm by then.
            CREATE TABLE task_sessions (
                task_id          TEXT NOT NULL REFERENCES tasks (id),
                number           INTEGER NOT NULL,
                worker_id        TEXT NOT NULL,
                agent            TEXT,
                model            TEXT,
                agent_session_id TEXT, -- the agent's own, once it told it
                stop_pending     INTEGER NOT NULL DEFAULT 0,
                started_at       TEXT NOT NULL,
                ended_at         TEXT,
                end_reason       TEXT,
                PRIMARY KEY (task_id, number)
            );
            CREATE UNIQUE INDEX task_sessions_open ON task_sessions (task_id) WHERE ended_at IS NULL;
            CREATE INDEX task_sessions_worker ON task_sessions (worker_id) WHERE ended_at IS NULL;

            INSERT INTO task_sessions (task_id, number, worker_id, agent, model, agent_session_id, stop_pending, started_at, ended_at, end_reason)
            SELECT t.id, t.assignment, t.worker_id, t.agent, t.model, t.session_id, t.stop_pending,
                   COALESCE((SELECT e.occurred_at FROM task_events e WHERE e.task_id = t.id AND e.kind = 'Assigned' ORDER BY e.id DESC LIMIT 1), t.updated_at),
                   CASE WHEN t.status IN ('Done', 'Failed', 'Cancelled') THEN t.updated_at END,
                   CASE WHEN t.status IN ('Done', 'Failed', 'Cancelled') THEN t.status END
            FROM tasks t WHERE t.worker_id IS NOT NULL;

            -- Runs from before have no session, as which of them shared one was not kept.
            ALTER TABLE task_runs RENAME TO session_runs;
            ALTER TABLE session_runs ADD COLUMN session INTEGER;

            ALTER TABLE tasks DROP COLUMN worker_id;
            ALTER TABLE tasks DROP COLUMN session_id;
            ALTER TABLE tasks DROP COLUMN stop_pending;
            ALTER TABLE tasks DROP COLUMN turns;
            """),
        new(
            46,
            "reviews given to sessions",
            """
            -- What each session was given of the reviews that asked for changes. The session may be the task's next, which has
            -- no row in task_sessions yet.
            CREATE TABLE session_reviews (
                task_id      TEXT NOT NULL REFERENCES tasks (id),
                session      INTEGER NOT NULL,
                repository   TEXT NOT NULL,
                review_id    INTEGER NOT NULL,
                content_hash TEXT NOT NULL,
                PRIMARY KEY (task_id, session, repository, review_id)
            );

            -- Not taken over: it says up to which id reviews were read, but neither which nor what they said.
            ALTER TABLE task_changes DROP COLUMN review_cursor;
            """),
        new(
            47,
            "authors of the commits on a forge",
            """
            ALTER TABLE forges ADD COLUMN author_name TEXT;
            ALTER TABLE forges ADD COLUMN author_email TEXT;
            """),
        new(
            48,
            "issues whose tasks were deleted",
            """
            -- Not taken again for their label, which they may still have.
            CREATE TABLE dismissed_issues (
                repository TEXT NOT NULL,
                number     INTEGER NOT NULL,
                PRIMARY KEY (repository, number)
            );
            """),
        new(
            49,
            "forges signed in to as an app",
            """
            -- With it, the token is the app's private key.
            ALTER TABLE forges ADD COLUMN app_id TEXT;
            """),
        new(
            50,
            "projects",
            """
            -- What a person sees together; JSON arrays of names in repositories and workspaces.
            CREATE TABLE projects (
                name         TEXT PRIMARY KEY,
                repositories TEXT NOT NULL,
                workspaces   TEXT NOT NULL
            );
            """),
        new(
            51,
            "issues only closed, no longer reported on",
            """
            ALTER TABLE tasks ADD COLUMN issue_closed INTEGER NOT NULL DEFAULT 0;
            UPDATE tasks SET issue_closed = 1 WHERE issue_reported = 'done';
            ALTER TABLE tasks DROP COLUMN issue_reported;
            """),
        new(
            52,
            "where releases are",
            """
            -- One row once the master was told, with NULL for nowhere; without it the settings say where.
            CREATE TABLE release_source (
                id     INTEGER PRIMARY KEY CHECK (id = 1),
                source TEXT
            );
            """),
        new(
            53,
            "the conversation with a task's agent",
            """
            -- The whole text of an event whose summary is cut, or what a tool was used on.
            ALTER TABLE task_events ADD COLUMN text TEXT;

            -- Of a person's message: when the agent took it up, and whether it was given with a session's prompt, and so is read once that starts.
            ALTER TABLE task_events ADD COLUMN read_at TEXT;
            ALTER TABLE task_events ADD COLUMN with_prompt INTEGER NOT NULL DEFAULT 0;
            CREATE UNIQUE INDEX task_events_person ON task_events (task_id, message_id) WHERE kind = 'PersonMessage';
            """),
        new(
            54,
            "comments on pull requests given to an agent",
            """
            -- Of a person's message with comments: JSON of what the person wrote and of the comments, which the text holds as one.
            ALTER TABLE task_events ADD COLUMN parts TEXT;
            """),
    ];
}
