# AgentSwarm

A master node schedules coding tasks onto worker nodes; each worker runs a Claude Agent SDK session for the task
in a git worktree and reports its progress, result and cost back over NATS JetStream.
The design and the staged MVP plan are in [docs/concept.md](docs/concept.md).

Stage 1 is implemented: a master and one worker on one machine, tasks entered by hand through an HTTP API.

## Layout

| Path | What it is |
|---|---|
| `src/AgentSwarm.Contracts` | Message envelope, message types and NATS subjects shared by master and worker |
| `src/AgentSwarm.Messaging` | SQLite storage, transactional outbox and inbox, NATS publishing and consuming |
| `src/AgentSwarm.Master` | Master: task API, worker registry, scheduler, worker event handling |
| `src/AgentSwarm.Worker` | Worker: git worktrees, sidecar process runtime, task execution |
| `sidecar/` | Python sidecar that runs one Agent SDK session, speaking JSON lines over stdio |
| `tests/` | .NET tests, including a full-cycle test with a fake sidecar |
| `compose.yaml` | Local NATS server with JetStream |

## Prerequisites

- .NET 10 SDK
- Docker (for the local NATS server and the tests that need one)
- [uv](https://docs.astral.sh/uv/) and Python 3.11 or later, for the sidecar
- Git
- An Anthropic API key in `ANTHROPIC_API_KEY`, for real agent runs

## Running locally

Start NATS:

```shell
docker compose up -d
```

Start the master; its API listens on `http://localhost:5080`:

```shell
dotnet run --project src/AgentSwarm.Master
```

Tell the worker which repositories it may work on: a name the tasks refer to, mapped to a local clone.
An environment variable keeps the path out of `appsettings.json`, for example in PowerShell:

```powershell
$env:Worker__Repositories__app = "D:\src\my-app"
dotnet run --project src/AgentSwarm.Worker
```

The worker registers with the master, then waits for tasks. Each task runs on branch `agent/<task id>` in a
worktree under `src/AgentSwarm.Worker/data/workspaces`; whatever the agent leaves uncommitted is committed when the
session succeeds. The branch is not pushed.

Create a task and follow it:

```shell
curl -X POST http://localhost:5080/tasks -H "Content-Type: application/json" \
  -d "{\"repository\":\"app\",\"title\":\"Add a CONTRIBUTING.md\",\"description\":\"Describe how to build and test.\"}"
curl http://localhost:5080/tasks
curl http://localhost:5080/tasks/<task id>
```

A task goes `Queued` → `Assigned` → `Running` → `InReview` (or `Failed`); the details include the branch, commit,
session id, turns, tokens, cost and the recorded events.

The sidecar's limits (allowed tools, permission mode, turns, budget, model) are under `Sidecar` in the worker's
`appsettings.json`.

## Tests

```shell
dotnet test --solution AgentSwarm.slnx
```

The messaging and full-cycle tests start a NATS container, so Docker must be running. None of the tests call the
Claude API: the worker tests and the full-cycle test use a fake sidecar.

The sidecar has its own tests:

```shell
cd sidecar
uv run pytest
```
