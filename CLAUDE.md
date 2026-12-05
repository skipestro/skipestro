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
worker→master events to the `master` consumer. Registration is a core NATS request on `swarm.master.register`.
Subject tokens must match `Subjects.IsValidToken`. The correlation id of task messages is the task id.
Nothing has been released yet, so messages and contracts change freely without raising `Protocol.Version`: master and
workers are always built and installed together.

**Master flow.** `POST /tasks` → `Queued`; `TaskTargets` works out the task's working copy from the catalog (a
repository alone, or a workspace's root with members, defaults and test dependencies) into `task_repositories`.
`Scheduler` (on a timer) picks a registered worker that serves every one of those repositories, has a free slot
and reported a way to sign in to Claude (`RegisterRequest.AgentAuth`, worked out by the worker's `AgentCredentials`),
sets `Assigned` and enqueues `AssignTask` (with the workspace layout appended to the prompt, and per repository
the forge user the master acts as, `IForge.GetCommitAuthorAsync`, as the author of the agent's commits) in one
transaction.
`CatalogValidator` stops the master from starting with a catalog whose workspaces point at nothing. `WorkerEventApplier`
applies `TaskProgress` / `TaskResult` (ignoring events from a worker that does not own the task) and moves the task
to `Running`, then `InReview` / `Failed` / `Cancelled`; a failed or cancelled result also sends `ReleaseTask`, so
the worker drops that working copy and a retry starts afresh.

**Worker flow.** `WorkerCommandApplier` stores an assigned task in `local_tasks` (`Pending`). `TaskExecutor` picks
pending tasks up to `Slots`, builds the working copy (`GitWorkspaceManager`: one bare clone per repository under
`cache/`, a worktree per task under `tasks/<taskId>` on branch `agent/<taskId>`, reused if it exists, commits by
the given author with the worker id added to its name, set in the cache's config; members go
inside the root's worktree and are listed in the root cache's `info/exclude`), runs each repository's
`provision-worker` hook (`RepositoryHooks`: read from the base branch in the cache, run by `pwsh` one at a time with
`Worker:HookTimeout`, skipped while its blob id matches `provisioned_hooks`; a failure fails the task before the
session), streams `IAgentRuntime` events as progress, gives the session one more turn if it left changes uncommitted, pushes the
branches that moved past their base (never forced) and reports the result with the pushed changes — all via
the outbox. Tasks left `Running` by a shutdown are reset to `Pending` at start. A released working copy that
cannot be removed yet (a process of the ended session still holds it) stays `Releasing` and is tried again after
`TaskExecutor.ReleaseRetryDelay`; no failure of an executor round stops the worker.

**Forge flow** (`Forges/`). `ForgeSyncService` runs `ForgeSynchronizer` in rounds: import open issues assigned to the
master's forge user (the owner of its token) as tasks, once per issue (`repo:<member>` labels pick a workspace
task's members, a `model:<name>` label the model it runs on, else `Master:DefaultModel`, carried by `AssignTask`), open a pull request (`IForge`) per pushed change of
a task in review into the task's base branch and keep each description linking the issue (`Closes #N` in the
issue's repository) and the sibling pull requests, check pull requests (all merged → `Done` + `ReleaseTask`, and the
issue is closed; one closed unmerged → `Cancelled` + `ReleaseTask`, with what was merged in `tasks.error`; new
changes-requested reviews → `ContinueTask` to the same worker's session, grouped by repository, or back to the queue
with the reviews in the prompt if the worker was removed), and tell each issue of its task's state by comments.
The state lives in SQLite only, no labels carry it; a failed or cancelled task is queued again by
`TaskStore.RetryAsync` (`POST /tasks/{id}/retry`, a button in the web UI), never from the issue. Forge calls are
outside transactions and repeatable; `tasks.issue_reported`, `task_changes.pr_number` and `task_changes.pr_body`
record what is done. `ForgejoAdapter` is the only
`ITaskSource`/`IForge`; `IForgeRegistry` maps catalog repositories to adapters.

**Web UI** (`Components/`). Blazor with interactive server rendering, pages under `/ui` (`/` redirects
there) so they never shadow an API route. Pages derive from `LivePage`, which reloads their data once a second
after the first interactive render. The UI only shows state, its one action being the retry. `MasterApp` pins `ApplicationName` to the master assembly so that
`MapStaticAssets` finds its manifest when a test host builds the app.

**Installed nodes.** `MasterApp` and `WorkerApp` run as the Windows services `AgentSwarm-Master` and
`AgentSwarm-Worker` when started as one (content root then = their own folder); the master serves `GET /health`.
`NodeConfiguration` (in Messaging) adds the JSON file named by `AGENTSWARM_CONFIG` (the installer's settings outside
the program folder) after `appsettings.json`, below environment variables. The worker's `appsettings.json` holds what
an installed node needs; `dotnet run` uses the Development environment (`Properties/launchSettings.json`), whose
`appsettings.Development.json` starts the sidecar through `uv` from the source tree. Before every task the worker adds the
machine's and user's PATH, re-read from the registry, to its own (`SearchPath`), since a service keeps the
environment it started with. `deploy/publish.ps1` builds both nodes and copies the sidecar's sources;
`deploy/install-master.ps1` and `deploy/install-worker.ps1` (helpers in `deploy/NodeSetup.ps1`, dot-sourced) need
administrator rights, so they are checked by hand on this machine, not by the tests.

**Sidecar protocol.** One JSON line on stdin starts the session (snake_case options); stdout carries JSON-line events
(`session_started`, `message`, `tool_use`, then one final `result` / `error` / `cancelled`); a `cancel` line or stdin
EOF stops it; logs go to stderr. `SidecarAgentRuntime` turns an exit without a final event into an error. The session
runs on Claude Code's own system prompt with `AgentRules.SystemPrompt` appended (unattended, stay in the working copy,
commit but never push) and loads project settings only (`setting_sources=["project"]`), so the repository's CLAUDE.md
counts and the settings of the account the worker runs as do not.
`tests/AgentSwarm.FakeSidecar` implements the same protocol (`FAKE_SIDECAR_MODE`: success, error, crash, hang) and is
what worker and integration tests run.

**Schemas.** Each node has its own SQLite file with embedded migrations: `MessagingSchema` (version 1) plus
`MasterSchema` / `WorkerSchema` (from version 10). Add a new numbered migration; never edit an applied one.

## Gotchas

- Configuration binding appends to pre-filled collections, so option classes start lists and dictionaries empty and
  defaults live in `appsettings.json`. Hosts built in tests clear configuration sources first, because both nodes'
  `appsettings.json` get copied into the test output.
- Test helpers shared across projects (`tests/Shared/*`, `TestDatabase.cs`, `NatsServer.cs`) are linked with
  `<Compile Include>`, not referenced; internals are exposed to test projects through `InternalsVisibleTo`.
- The machine's git is 2.25: no `git init -b`, no newer porcelain flags.

## Forgejo access

The repository is hosted on a local Forgejo at http://localhost:3300 (SSH on port 2222). Claude works with its
issues and pull requests as the Forgejo user `claude`:

- `tea` CLI, default login `forgejo-local`; pass `--repo Its-my-diy/AgentSwarm` to be explicit. Issues:
  `tea issues create|edit|close|reopen`, `tea comment`. Pull requests: `tea pulls create`,
  `tea pulls approve <n> <text>`, `tea pulls reject <n> <reason>` (requests changes).
- Anything `tea` lacks goes to the API: `http://localhost:3300/api/v1`, header `Authorization: token <token>`. Reviews
  with inline comments use `POST /repos/{owner}/{repo}/pulls/{n}/reviews`, since `tea pulls review` needs an
  interactive terminal.
- The token is in the user-level environment variable `FORGEJO_TOKEN`; if the process does not see it, read it with
  `[Environment]::GetEnvironmentVariable('FORGEJO_TOKEN','User')`. Never print it.
- Forgejo refuses an approve or reject from the pull request's own author, so pull requests opened by `claude` are
  reviewed by a human.
- Issues and pull requests share one number sequence.
- Assigning an issue to the master's bot user hands it to AgentSwarm (forge flow above); do not do it by hand unless
  the task is about that flow.

## Conventions

- Commit messages follow Conventional Commits (`feat:`, `docs:`, `chore:`), describing what changed and why.
- Code, comments and docs in English. Files use LF line endings (`.gitattributes`, `.editorconfig`); test method
  names use underscores.
