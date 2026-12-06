# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AgentSwarm: a master node schedules coding tasks onto worker nodes; each worker runs a Claude Agent SDK session in a
git worktree through a Python sidecar and reports back over NATS JetStream. The design and the staged MVP plan live in
`docs/concept.md` — read it before changing behaviour, and keep its stage status in step with the code.

## Commands

```shell
dotnet build AgentSwarm.slnx
dotnet test --solution AgentSwarm.slnx                      # all .NET tests; needs Docker running
dotnet test --project tests/AgentSwarm.Master.Tests          # one project
dotnet test --project tests/AgentSwarm.Worker.Tests -- --filter-method "*Successful_run*"   # one test
cd sidecar && uv run pytest                                  # sidecar tests (-k <name> for one)
docker compose up -d                                         # local NATS with JetStream for manual runs
dotnet run --project src/AgentSwarm.Master                   # API on http://localhost:5080
dotnet run --project src/AgentSwarm.Worker                   # set Worker__Repositories__<name>=<clone path>
```

- Tests run on Microsoft.Testing.Platform (set in `global.json`), so use `--solution` / `--project` and pass test
  filters after `--`. There is no VSTest adapter; do not add `Microsoft.NET.Test.Sdk`.
- `TreatWarningsAsErrors` plus `AnalysisLevel latest-recommended`: analyzer findings (CA1859, CA1822, CA1711, …)
  break the build. Fix them rather than suppressing, unless the suppression belongs repo-wide in
  `Directory.Build.props`.
- Package versions are central in `Directory.Packages.props`; `PackageReference` items carry no version.
- No test calls the Claude API. Messaging and the full-cycle tests start a `nats:2.11` container via Testcontainers;
  the Forgejo tests start `codeberg.org/forgejo/forgejo:<version>-rootless` (pinned in `ForgejoServer`), whose
  pull requests update asynchronously after a push — wait for them rather than asserting at once.

## Architecture

**Projects.** `Contracts` (envelope, message records, subjects) ← `Messaging` (SQLite, outbox/inbox, NATS) ←
`Master` (ASP.NET minimal API) and `Worker` (generic host). `sidecar/` is a separate Python package run by the worker
as a child process (`uv run --project ../../sidecar agentswarm-sidecar`).

**Reliable messaging — the core invariant.** Every state change and the messages it causes are written in one SQLite
transaction: the handler gets the `IDbTransaction` and calls `Outbox.EnqueueAsync`; `OutboxRelay` publishes later
with `Nats-Msg-Id` = message id (JetStream dedup window 10 min). Incoming envelopes go through
`InboxProcessor.ProcessAsync`: dedup by message id, then ordering by a per-(sender, correlation) `seq` cursor;
out-of-order messages are NAKed for redelivery. The message is acked only after the transaction commits. Never publish
to NATS directly from business code, and never ack before the commit.

**Topology** (`Subjects`, `StreamTopology`). Stream `COMMANDS` (`swarm.worker.<workerId>.cmd`, work queue, one durable
consumer per worker) carries master→worker commands; stream `EVENTS` (`swarm.evt.<workerId>.<taskId>`) carries
worker→master events to the `master` consumer. Registration is a core NATS request on `swarm.master.register`;
heartbeats are core publishes on `swarm.worker.<workerId>.hb` (`Worker:HeartbeatInterval`), which the master notes in
`workers.last_seen_at`, ignoring workers it does not know, and shows a worker online for `Master:WorkerOfflineAfter`.
Subject tokens must match `Subjects.IsValidToken`. The correlation id of task messages is the task id.
Nothing has been released yet, so messages and contracts change freely without raising `Protocol.Version`: master and
workers are always built and installed together.

**Master flow.** `POST /tasks` → `Queued`; `TaskTargets` works out the task's working copy from the catalog (a
repository alone, or a workspace's root with members, defaults and test dependencies) into `task_repositories`, each
with its task branch, named once for every run of the task: the name given (`branches`), else the one `BranchNames`
makes from the repository's `BranchTemplate` or `Master:BranchTemplate` (`{issue}`, `{slug}`, `{taskId}`,
`{shortId}`, `{repo}`). A template that cannot name it (no value for a placeholder, a title mostly not in Latin
letters, an empty slug, a name too long, invalid or another task's in the repository, case ignored) leaves it unnamed
with the reason in `branch_reason` and a `BranchUnnamed` event, and its agent proposes names for a person to choose
from (below); tasks from before the names have `agent/<taskId>`.
`Scheduler` (on a timer) picks a registered, online worker that serves every one of those repositories, runs no other
task and reported a way to sign in to Claude (`RegisterRequest.AgentAuth`, worked out by the worker's `AgentCredentials`),
sets `Assigned` and enqueues `AssignTask` (with the workspace layout appended to the prompt, and per repository
its branch, or why it has none, and the forge user the master acts as, `IForge.GetCommitAuthorAsync`, as the author of
the agent's commits) in one transaction.
`CatalogValidator` stops the master from starting with a catalog whose workspaces point at nothing. `WorkerEventApplier`
applies `TaskProgress` / `TaskResult` (ignoring events from a worker that does not own the task) and moves the task
to `Running`, then `InReview` / `Failed` / `Cancelled`, or `AwaitingAnswer` with the agent's questions stored as a new
round in `task_questions`; a `TaskUsage` (one model response's tokens, from any worker,
since tokens spent stay spent) goes into `message_usage`, keyed by task and message id and keeping the larger count
of each kind, with its cost in millionths of a dollar reckoned by `UsagePricing` from `Master:Pricing` (per model id,
else the longest id it starts with; none, no cost), and a task's tokens and cost are summed from there; a failed or cancelled result also sends `ReleaseTask`, so
the worker drops that working copy and a retry starts afresh. What the worker reports and every step the master
takes with a task (assignment, stop, continue, requeue, cancel, retry, review sent back, merge) go into
`task_events` through `TaskEvents`, in the transaction of the change they record.
`TaskQuestions` (`POST /tasks/{id}/answers`, the task page's form) takes an answer to every open question and sends
the answers as `ContinueTask` to the session that asked (`Assigned`), or queues the task with them in
`pending_message` if its worker was removed; a task awaiting answers leaves its worker free, waits with no time limit
and may be requeued or cancelled instead. A question of kind `BranchName` (stored as such only for a repository of
the task whose branch has no name) names that branch: the note of the answer as a name of the person's own, else the
chosen option's label, checked as `BranchNames` checks a given name; the name goes into `task_repositories` and to the
worker in `ContinueTask.Branches`.
`TaskControl` (`POST /tasks/{id}/stop|continue|requeue|cancel`, buttons on the task page) stops a queued, assigned or
running task: it becomes `Stopped` at once and `CancelTask` goes to its worker, whose cancelled result (`stop_pending`
until it arrives) says the run ended; the worker pushes nothing and keeps the working copy. Only then are Continue
(`ContinueTask`; queued again if no session started), Back to the queue (`ReleaseTask`, `Queued`) and Cancel
(`ReleaseTask`, `Cancelled`) possible.
`TaskDeletion` (`DELETE /tasks/{id}`, a Delete button on the task page) removes a `Done`, `Failed` or `Cancelled` task with its
events, decisions, changes and repositories in one transaction, and sends `ReleaseTask` if it had a worker; its
`message_usage` rows stay (no foreign key to `tasks`), so the usage statistics do not change. A task from an issue that is
still open and assigned to the master's user is imported again.

**Worker flow.** `WorkerCommandApplier` stores an assigned task in `local_tasks` (`Pending`). `TaskExecutor` runs
pending tasks one at a time, oldest first, builds the working copy (`GitWorkspaceManager`: one bare clone per repository under
`cache/`, a worktree per task under `tasks/<taskId>` on the task branch the master named, `agent/<taskId>` while it
has none, reused if it exists and moved to the name once given (renamed, or onto the remote's branch of that name if
nothing was done yet), commits by
the given author with the worker id added to its name, set in the cache's config; members go
inside the root's worktree and are listed in the root cache's `info/exclude`), runs each repository's
`provision-worker` hook (`RepositoryHooks`: read from the base branch in the cache, run by `pwsh` one at a time with
`Worker:HookTimeout`, skipped while its blob id matches `provisioned_hooks`; a failure fails the task before the
session), streams `IAgentRuntime` events as progress and each model response's tokens as `TaskUsage` at once, reports a session
that asked a person questions as `AwaitingAnswers` with them (pushing nothing, keeping the working copy and session
for the `ContinueTask` with the answers), heads the prompt while a branch has no name with what the agent is to do
first (propose names, with the reason) and fails a session that proposes none even after one more turn asking for
them, gives the session one more turn if it left changes uncommitted, pushes the
branches that moved past their base (a rewritten one with `--force-with-lease` against the cache's
remote-tracking ref, so only a branch nobody else moved is replaced) and reports the result with the pushed changes — all via
the outbox. Tasks left `Running` by a shutdown are reset to `Pending` at start. A released working copy that
cannot be removed yet (a process of the ended session still holds it) stays `Releasing` and is tried again after
`TaskExecutor.ReleaseRetryDelay`; no failure of an executor round stops the worker.

**Forge flow** (`Forges/`). `ForgeSyncService` runs `ForgeSynchronizer` in rounds: import open issues assigned to the
master's forge user (the owner of its token) as tasks, once per issue (`repo:<member>` labels pick a workspace
task's members, a `model:<name>` label the model it runs on, else `Master:WorkspaceModel` for a root task with members or
`Master:DefaultModel`, carried by `AssignTask`), open a pull request (`IForge`) per pushed change of
a task in review into the task's base branch and keep each description linking the issue (`Closes #N` in the
issue's repository) and the sibling pull requests, check pull requests (all merged → `Done` + `ReleaseTask`, and the
issue is closed; one closed unmerged → `Cancelled` + `ReleaseTask`, with what was merged in `tasks.error`; new
changes-requested reviews → `ContinueTask` to the same worker's session, grouped by repository, or back to the queue
with the reviews in the prompt if the worker was removed), and tell each issue of its task's state by comments,
the questions of each round among them (`issue_reported` = `questions:<round>`).
The state lives in SQLite only, no labels carry it; a failed or cancelled task is queued again by
`TaskStore.RetryAsync` (`POST /tasks/{id}/retry`, a button in the web UI), never from the issue; a note given
with it goes into `tasks.pending_message`, which the scheduler appends to the next session's prompt as it stands
(a review for a task whose worker is gone goes there too). Forge calls are
outside transactions and repeatable; `tasks.issue_reported`, `task_changes.pr_number` and `task_changes.pr_body`
record what is done. `ForgejoAdapter` is the only
`ITaskSource`/`IForge`; `IForgeRegistry` maps catalog repositories to adapters.

**Web UI** (`Components/`). Blazor with interactive server rendering on Fluent UI Blazor v5
(`Microsoft.FluentUI.AspNetCore.Components`, and its `.Charts` package, MIT, listed in `THIRD-PARTY-NOTICES.md`), pages under `/ui` (`/`
redirects there) so they never shadow an API route. `MainLayout` is a `FluentLayout`: a header with the swarm's
counts (`SwarmSummary`) and the theme switch, a `FluentNav` menu, the page. Pages and live parts derive from
`LivePage`, which reloads their data once a second after the first interactive render. The dashboard (`/ui`)
lists the tasks that wait for a person and the workers offline past `Master:WorkerLostAfter` that hold tasks
(`TaskAttention`) and shows a `WorkerCard` per worker from `WorkerRegistry.ListAsync` (online or not, its `WorkerState`, current task, that task's
latest event, the tasks it holds in review or stopped, the version it registered with, in red when it is not the
master's own, which the header shows). The task list (`/ui/tasks`) filters by
`TaskFilter` (kept in `?filter=`); the task page offers the stop, continue, requeue, cancel and retry actions of
`TaskControl` and `TaskStore`, shows a task awaiting answers its open questions (`QuestionForm`: a radio group for a
question with one answer, checkboxes for one with several, the recommended options chosen at first; what the person
chose is kept in the component across the page's reloads until it is sent) and every round of them under Decisions
(`DecisionList`), and shows the task's events by run (`EventRuns`, the run kept in `?run=`, the latest
followed when none is chosen), each run with the tokens and cost of the model responses recorded since its worker
started it (both stamped by the worker's clock). The usage page (`/ui/usage`) shows `UsageReport`'s summary of `message_usage` for a
`UsagePeriod` (`?period=`) by hour or day (`?by=`): SQL sums per UTC hour and model, the hours land in the master's
time zone, and `UsageChart` makes the stacked bars of tokens by kind with the cost as a line (round ticks on both
axes; the cost axis takes no tick format in Fluent UI Charts 5.1.0, so below a dollar it reads in thousandths, `25m`,
a known limitation left as is); its period and
grouping switches are plain links, since `FluentTabs` calls back while it is torn down. Styling uses the theme's tokens in `wwwroot/app.css`, so both themes apply.
`MasterApp` pins `ApplicationName` to the master assembly so that `MapStaticAssets` finds its manifest when a test
host builds the app.

**MCP server** (`Mcp/SwarmTools.cs`). `/mcp` serves the same operations to an agent such as Claude Code over
Streamable HTTP, stateless, without authentication like the API (`Master:Mcp:Enabled`, on by default):
`list_tasks`, `get_task`, `get_task_log` (paged by event id), `create_task` (through `TaskCreation`, as `POST /tasks`),
`control_task` (stop, continue, requeue, cancel, retry, delete), `answer_questions`, `list_workers`, and
`wait_for_task`, which polls the task every `Master:Mcp:WaitPollInterval` until it reaches one of the given states or
its timeout (at most 10 minutes, so a client's own call timeout is not hit; the caller calls again), reporting progress
meanwhile, and returns it with the log events after the caller's cursor; a refusal is an `McpException` carrying the
API's reason. It is registered for interactive sessions in user scope outside this
repository, never in a committed `.mcp.json`, which AgentSwarm's own agents would load.

**Installed nodes.** `MasterApp` and `WorkerApp` run as the Windows services `AgentSwarm-Master` and
`AgentSwarm-Worker` when started as one (content root then = their own folder); the master serves `GET /health` and
`GET /version`. `NodeVersion` (in Messaging) is the build's informational version, which a worker sends in
`RegisterRequest.Version` and the master keeps in `workers.version`.
`NodeConfiguration` (in Messaging) adds the JSON file named by `AGENTSWARM_CONFIG` (the installer's settings outside
the program folder) after `appsettings.json`, below environment variables. The worker's `appsettings.json` holds what
an installed node needs; `dotnet run` uses the Development environment (`Properties/launchSettings.json`), whose
`appsettings.Development.json` starts the sidecar through `uv` from the source tree. Before every task the worker adds the
machine's and user's PATH, re-read from the registry, to its own (`SearchPath`), since a service keeps the
environment it started with. `deploy/publish.ps1` builds both nodes and copies the sidecar's sources, stamped with
the commit's version from GitVersion (`GitVersion.yml`: trunk-based, no tags, every commit on master raises it by
its Conventional Commits type; the tool is pinned in `.config/dotnet-tools.json`); ordinary builds stay `1.0.0`.
`deploy/install-master.ps1` and `deploy/install-worker.ps1` (helpers in `deploy/NodeSetup.ps1`, dot-sourced) need
administrator rights, so they are checked by hand on this machine, not by the tests. The worker's installer rebuilds
the sidecar's package in its environment on every run (`--reinstall-package`): uv keeps a built copy of an unchanged
version, new sources or not.

**Sidecar protocol.** One JSON line on stdin starts the session (snake_case options); stdout carries JSON-line events
(`session_started`, `message`, `tool_use`, `usage` with one model response's tokens by kind, sent once per change of
them since the messages of a response repeat its usage, then one final `result` / `error` / `cancelled`). A response's
messages carry its usage from before the model finished, so their output tokens fall short: the session streams partial
messages (`include_partial_messages`) and `ResponseStreams` sends the final counts from each response's `message_delta`,
the main agent's and each subagent's apart by `parent_tool_use_id`. A `cancel` line or stdin
EOF stops it; logs go to stderr. The session gets an in-process MCP tool, `mcp__agentswarm__ask_person` (`questions.py`), in
place of Claude Code's own `AskUserQuestion`: it checks the agent's questions (1–4, each with 2–5 options, exactly one
recommended unless `multi_select`) and tells it to end its turn, and the `result` carries them as `questions`. A start
listing `unnamed_branches` (repository and reason) adds `mcp__agentswarm__propose_branch_name`: up to five names for one
of those repositories, the first recommended, become a question of kind `branch_name` with the reason in its context.
`SidecarAgentRuntime` turns an exit without a final event into an error. The session
runs on Claude Code's own system prompt with `AgentRules.SystemPrompt` appended (unattended, stay in the working copy,
commit but never push, no fetch: `origin/*` is as fresh as the run's start) and loads project settings only (`setting_sources=["project"]`), so the repository's CLAUDE.md
counts and the settings of the account the worker runs as do not.
`tests/AgentSwarm.FakeSidecar` implements the same protocol (`FAKE_SIDECAR_MODE`: success, questions, error, crash, hang, nameless;
given `unnamed_branches`, success and questions first propose `fake/<repository>`) and is what worker and integration
tests run.

**Schemas.** Each node has its own SQLite file with embedded migrations: `MessagingSchema` (version 1) plus
`MasterSchema` / `WorkerSchema` (from version 10). Add a new numbered migration; never edit an applied one.

## Gotchas

- Configuration binding appends to pre-filled collections, so option classes start lists and dictionaries empty and
  defaults live in `appsettings.json`. Hosts built in tests clear configuration sources first, because both nodes'
  `appsettings.json` get copied into the test output.
- Test helpers shared across projects (`tests/Shared/*`, `TestDatabase.cs`, `NatsServer.cs`) are linked with
  `<Compile Include>`, not referenced; internals are exposed to test projects through `InternalsVisibleTo`.
- The machine's git is 2.25: no `git init -b`, no newer porcelain flags.

## Issues and pull requests

Issues and pull requests live on the project's Forgejo (`Its-my-diy/AgentSwarm`) and share one number sequence.
Assigning an issue to the master's bot user hands it to AgentSwarm (forge flow above); do not do it by hand unless the
task is about that flow. How a session reaches the forge depends on the machine: `CLAUDE.local.md`, where there is
one, says how.

## Conventions

- Commit messages follow Conventional Commits (`feat:`, `docs:`, `chore:`), describing what changed and why.
- Never merge the base branch into a working branch; rebase the branch onto it instead.
- Code, comments and docs in English. Files use LF line endings (`.gitattributes`, `.editorconfig`); test method
  names use underscores.
