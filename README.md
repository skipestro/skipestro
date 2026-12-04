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

The master keeps the repository catalog: the name tasks refer to, the URL workers clone from and push to, and
the base branch task branches start from. Start it with one entry, here through environment variables in
PowerShell; its API listens on `http://localhost:5080`:

```powershell
$env:Master__Repositories__app__Url = "ssh://git@forge.example/team/app.git"
$env:Master__Repositories__app__BaseBranch = "main"
dotnet run --project src/AgentSwarm.Master
```

Tell the worker which catalog repositories it serves and how it reaches them: a deploy key with write access, or
nothing for a remote git can reach on its own (e.g. a local path):

```powershell
$env:Worker__Repositories__app__SshKeyPath = "C:\keys\app_deploy_key"
dotnet run --project src/AgentSwarm.Worker
```

The worker registers with the master, then waits for tasks. It keeps one bare clone per repository under
`src/AgentSwarm.Worker/data/workspaces/cache` and gives each task a worktree under `.../tasks/<task id>` on branch
`agent/<task id>`, started from the fresh base branch. The agent commits its own work; if it leaves changes
uncommitted, the worker asks it once more to commit them, and fails the task if they remain. After the run the
worker pushes the task branch; nothing is ever force-pushed.

Open `http://localhost:5080/` for the web UI: the task list, each task's details with its pull requests, session,
cost and events, and the registered workers. It is read-only and updates live; like the API it listens on
localhost only and has no sign-in.

### Tasks from Forgejo

The master takes tasks from Forgejo issues and opens a pull request for each. It acts as a bot user of its own:
create one, give it write access to the repositories, create an API token for it, and give each worker a deploy
key with write access. Then tell the master about the forge and put the repository on it:

```powershell
$env:Master__Forges__forgejo__Url = "https://forgejo.example/"
$env:Master__Forges__forgejo__Token = "<bot token>"
$env:Master__Repositories__app__Forge = "forgejo"
$env:Master__Repositories__app__Project = "team/app"
```

The task's state is carried by labels, which the master creates where they are missing:

| Label | Meaning |
|---|---|
| `agent:ready` | Set by a person: the issue is ready for an agent |
| `agent:in-progress` | The master took the issue; an agent works on it |
| `agent:review` | The pull request waits for a review |
| `agent:failed` | The agent could not finish; the issue has a comment with the reason |

The pull request says `Closes #<issue>`, so merging it closes the issue and ends the task. A review that requests
changes sends its comments to the same agent session, which pushes to the same pull request; closing the pull
request without merging cancels the task. Labelling a failed or cancelled issue `agent:ready` again starts it over.
Issues are polled every minute and pull requests every two minutes (`Master:IssuePollInterval`,
`Master:PullRequestPollInterval`).

A worker that is gone for good is taken out of the swarm with `curl -X DELETE http://localhost:5080/workers/<id>`:
its running tasks go to other workers, which continue from the pushed branches in a new session.

### Tasks by hand

Create a task and follow it:

```shell
curl -X POST http://localhost:5080/tasks -H "Content-Type: application/json" \
  -d "{\"repository\":\"app\",\"title\":\"Add a CONTRIBUTING.md\",\"description\":\"Describe how to build and test.\"}"
curl http://localhost:5080/tasks
curl http://localhost:5080/tasks/<task id>
```

A task goes `Queued` → `Assigned` → `Running` → `InReview` → `Done` (or `Failed`, `Cancelled`); the details include the pushed branch and
commit per repository, the session id, turns, tokens, cost and the recorded events.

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
