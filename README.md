# AgentSwarm

A master node schedules coding tasks onto worker nodes; each worker runs a Claude Agent SDK session for the task
in a git worktree and reports its progress, result and cost back over NATS JetStream.
What it does today: a master and workers on one machine, tasks from Forgejo issues or entered by hand, single
repositories and workspaces of several, pull requests followed through review to the merge, questions from the agent
answered by a person, a web UI that follows the tasks and starts failed ones again, and scripts that install both
nodes as Windows services, with repositories provisioning workers through hooks. How it works and why is in
[wiki/](wiki/INDEX.md); work still to do is in the issues, ideas not yet decided on the
[Roadmap](http://localhost:3300/Its-my-diy/AgentSwarm/wiki/Roadmap) wiki page.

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
| `deploy/` | Scripts that build the nodes and install them as Windows services |

## Prerequisites

- .NET 10 SDK
- Docker (for the local NATS server and the tests that need one)
- [uv](https://docs.astral.sh/uv/) and Python 3.11 or later, for the sidecar
- Git
- For real agent runs, a way for the agent to sign in to Claude: an API key in `ANTHROPIC_API_KEY`, a subscription
  token from `claude setup-token` in `CLAUDE_CODE_OAUTH_TOKEN`, or `claude` signed in to a subscription as the user
  the worker runs as. The worker tells the master which one it found when it registers; one that has none is
  flagged on the dashboard and given no tasks. An API key wins over a token, which wins over a stored sign-in.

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

Task branches are named once, when a task is created, from a template: `Master:BranchTemplate`
(`agent/{issue}-{slug}` in `appsettings.json`), or a repository's own `BranchTemplate`. A template takes `{issue}`
(the issue number), `{slug}` (the title in lower-case Latin letters and digits, joined by hyphens, at most 40
characters), `{taskId}`, `{shortId}` (the id's first eight characters) and `{repo}`. When the template gives no
usable name (the task has no issue, the title is mostly not in Latin letters, the name is longer than 100
characters, refused by git or another task's branch in the repository), the branch stays unnamed and the task page
says why. The agent then first proposes names that follow the repository's conventions, and the task waits for a
person to pick one on the task page or write their own in the note; the work is pushed under that name only. A
name can also be given with the task, `branches` in `POST /tasks` or the MCP `create_task`, and is refused if it is
no good.

```powershell
$env:Master__Repositories__app__BranchTemplate = "feature/{issue}-{slug}"
```

Tell the worker which catalog repositories it serves and how it reaches them. The machine's SSH key in
`Worker:SshKeyPath` serves every repository that names no key of its own; a repository's `SshKeyPath` overrides it,
and an empty one means none, for a remote git can reach on its own (e.g. a local path):

```powershell
$env:Worker__SshKeyPath = "C:\keys\worker_key"
$env:Worker__Repositories__app__SshKeyPath = ""   # a key of its own, none (empty), or left out for the machine's
dotnet run --project src/AgentSwarm.Worker
```

The worker registers with the master, then waits for tasks. It keeps one bare clone per repository under
`src/AgentSwarm.Worker/data/workspaces/cache` and gives each task a worktree under `.../tasks/<task id>` on the task
branch the master named, started from the fresh base branch. The agent commits its own work; if it leaves changes
uncommitted, the worker asks it once more to commit them, and fails the task if they remain. After the run the
worker pushes the task branch, and only it: a history the agent rewrote, such as a rebase onto the base branch,
replaces the pushed one with `--force-with-lease`, so a task branch someone else moved is never overwritten.

Open `http://localhost:5080/` for the web UI: a dashboard with the tasks that wait for a person (stopped ones,
ones failed in the last week, queued ones that no online worker able to sign in to Claude can take, and workers
offline for more than 10 minutes with the tasks that wait for them) and a card per registered worker (online while its heartbeats come, its state, the task
it runs and for how long, that task's latest event, and the tasks in review or stopped it still holds), the task
list, filtered to open, in review, finished or all tasks,
each task's details with its pull requests, cost and events split by run, the latest shown first (a run of tool
calls shows as one line, such as `Bash ×3, Read`, and the master's own steps, a review sent back or a retry with its
note, show among them), and the token usage of the last 24 hours, 7 or 30 days by hour or day, with its cost and a
breakdown by model. Tokens are counted per model response as the sessions run; their cost comes from the price table
in `Master:Pricing` (US dollars per million tokens of input, cache write, cache read and output, by model id), so
on a subscription it shows what the tokens would have cost, and a model missing there counts its tokens only. It updates live, follows the system's
light or dark theme until switched, and a task's page has its actions: stop a running task, then continue it, queue
it again or cancel it, and start a failed or cancelled one again; like the API it listens on localhost only and has
no sign-in.

### Tasks from Forgejo

The master takes tasks from Forgejo issues and opens a pull request for each. It acts as a bot user of its own:
create one, give it write access to the repositories, create an API token for it with the scopes `read:user` (the
master learns from it whose issues to take), `write:issue` and `write:repository`, and give each worker's SSH key
write access: as the key of a machine user with write access, or as a deploy key per repository. Then tell the master about the forge and put the repository on it:

```powershell
$env:Master__Forges__forgejo__Url = "https://forgejo.example/"
$env:Master__Forges__forgejo__Token = "<bot token>"
$env:Master__Repositories__app__Forge = "forgejo"
$env:Master__Repositories__app__Project = "team/app"
```

An open issue nobody is assigned to is listed as a draft (see *Drafts* below) and left alone until it is ready for an
agent. An open issue assigned to the bot becomes a task, once: the task's state lives in the master and is shown in the
web UI, and the master tells the issue by comments when it takes it, when the pull request waits for review, when
a review is worked in, and why the task failed or was cancelled. The pull request says `Closes #<issue>`, so
merging it closes the issue and ends the task. A review that requests changes sends its comments to the same agent session, which pushes to the
same pull request; closing the pull request without merging cancels the task. A failed or cancelled task is
started again from the master, with the button on its page or `curl -X POST http://localhost:5080/tasks/<id>/retry`,
as a new session that starts from what earlier attempts pushed; a note typed next to the button (or
`-H 'Content-Type: application/json' -d '{"message":"..."}'`) is added to that session's prompt. The issue stays
assigned throughout. Issues are polled every minute and pull requests every two
minutes (`Master:IssuePollInterval`, `Master:PullRequestPollInterval`).

The agent's commits are by the bot: its full name (its login if it has none) with the worker's id added, such as
`AgentSwarm bot [worker-1]`, and its email, so Forgejo links them to the bot's account. The master sends them with
each task and the worker writes them into the repository's cached clone; it needs no settings for it. Commits in a
repository that is not on a forge are by `AgentSwarm [<worker id>] <agentswarm@localhost>`. To have the task
branches go away once their pull requests are merged, turn on *Delete pull request branch after merge by default*
in each repository's settings on Forgejo.

An issue in a workspace's root repository becomes a task on that workspace (see *Workspaces* below): labels such as
`repo:backend` pick its members (`Master:MemberLabelPrefix`), and without any it gets the workspace's default
members. An issue in a member repository runs in the member's home workspace. Each changed repository gets its own
pull request; every one links the issue and the task's other pull requests. The task is done once all of them are
merged, and the master then closes the issue itself. Reviews on any of them go back to the same session, grouped by
repository; one closed without merging cancels the task, and the issue's comment says which were merged already.

A label such as `model:haiku` on the issue picks the model its task runs on (`Master:ModelLabelPrefix`): an alias
Claude Code knows (`haiku`, `sonnet`, `opus`) or a full model id. A task that names none runs on
`Master:WorkspaceModel` if it works across a workspace (an issue in its root, with members), else on
`Master:DefaultModel`, and without those on the worker's `Agent:Model` or Claude Code's default. The model is not
checked in advance: a name Claude Code does not know fails the task. A rule of thumb: Haiku for simple changes that
need no design decisions (its label set by hand), Sonnet as the default, Opus for work across a workspace.

A worker that is gone for good is taken out of the swarm with `curl -X DELETE http://localhost:5080/workers/<id>`:
its running tasks go to other workers, which continue from the pushed branches in a new session.

### Tasks by hand

Create a task and follow it:

```shell
curl -X POST http://localhost:5080/tasks -H "Content-Type: application/json" \
  -d "{\"repository\":\"app\",\"title\":\"Add a CONTRIBUTING.md\",\"description\":\"Describe how to build and test.\",\"model\":\"haiku\"}"
curl http://localhost:5080/tasks
curl http://localhost:5080/tasks/<task id>
```

A task goes `Queued` → `Assigned` → `Running` → `InReview` → `Done` (or `Failed`, `Cancelled`, from which
`POST /tasks/<task id>/retry` queues it again, with an optional `{"message": "..."}` for the agent); the details include the repositories
of its working copy, the pushed branch and commit per repository, the model (null for the default), the session id,
turns, tokens, cost and the recorded events. `model` is optional, as for issues.

### Drafts

A draft is a task not ready for an agent yet: no worker gets it. Add `"draft": true` when creating a task, which then
needs no description, or leave an issue on the forge without an assignee. Queue it with the button on its page or with

```shell
curl -X POST http://localhost:5080/tasks/<id>/queue -H "Content-Type: application/json" -d "{\"description\":\"The spec.\"}"
```

whose body is optional and may also give `title`, `members`, `baseBranches`, `branches` and `model`; what is left out
stays as the draft has it. The issue of a draft is assigned to the bot by this. Assigning it to the bot on the forge
queues the draft as it stands; assigning it to a person or closing it removes the draft.

### Reviewing a task

A task in review is decided on with its pull requests on Forgejo, or without leaving the master, with the buttons on
its page or the API:

- **Accept** (`POST /tasks/<id>/accept`) merges its pull requests, each the way its repository merges by default, and
  the task is `Done`. If one cannot be merged, for a conflict say, the answer tells why and the task stays in review.
- **Send back** (`POST /tasks/<id>/send-back` with `{"message": "..."}`) gives the remarks to the same agent session
  and leaves them as a comment on the pull requests.
- **Decline** (`POST /tasks/<id>/decline`, optionally with `{"message": "..."}`) closes the pull requests without
  merging and cancels the task.

### Stopping a task

A queued, assigned or running task can be stopped with the **Stop** button on its page or
`curl -X POST http://localhost:5080/tasks/<id>/stop`, without stopping the worker service and the other tasks on it.
The worker cancels the session and pushes nothing: what the agent committed in that run stays in the worker's working
copy. The task is `Stopped` (shown as stopping until the worker confirms), holds no slot and waits on its worker with
no time limit; its issue is told. A stopped task has three ways out, each a button on its page:

- **Continue** (`POST /tasks/<id>/continue`) carries on in the same session on the same worker, with the working copy
  as it was left; a task stopped before its session started is queued again.
- **Back to the queue** (`POST /tasks/<id>/requeue`) drops the working copy and the session, unpushed commits included,
  and plans the task anew on any worker; what earlier runs pushed stays, and an open pull request stays open.
- **Cancel** (`POST /tasks/<id>/cancel`) drops the working copy; the task stays `Cancelled` until it is started again
  with retry.

### Questions from the agent

When a choice is not the agent's to make, it asks a person through its `ask_person` tool: up to four questions at
once, each with its options and the one it recommends, then it ends its turn. The worker pushes nothing and keeps the
working copy and the session; the task is `AwaitingAnswer`, holds no slot, waits with no time limit, is listed on the
dashboard and its issue is told the questions. The task's page takes the answers (one option, or any number for a
question that allows several, and an optional note), as does the API:

```shell
curl -X POST http://localhost:5080/tasks/<id>/answers -H "Content-Type: application/json" \
  -d "{\"answers\":[{\"questionId\":\"format\",\"chosen\":[\"md\"],\"note\":\"Keep it short.\"}]}"
```

Every open question needs an answer. The answers continue the same session on the same worker; if that worker has left
the swarm, the task is queued for a new session with the answers in its prompt. A task nobody wants to answer can be
sent **back to the queue** or **cancelled** instead, as a stopped one. `GET /tasks/<id>` lists every question with its
answer.

### Workspaces

Repositories worked on together form a workspace: a root repository holding what they share (agent instructions,
scripts, docs) with the member repositories in fixed folders inside it. Every repository, the root included, is a
catalog entry of its own; the workspace says where the members go:

```powershell
$env:Master__Workspaces__shop__Root = "shop"                      # catalog name of the root repository
$env:Master__Workspaces__shop__Members__backend = "backend"       # member -> folder inside the root
$env:Master__Workspaces__shop__Members__frontend = "frontend"
$env:Master__Workspaces__shop__Members__deploy = "ops/deploy"
$env:Master__Workspaces__shop__DefaultMembers__0 = "frontend"     # a task in the root that names none gets these
$env:Master__Workspaces__shop__TestDependencies__frontend__0 = "backend"  # the frontend's tests need the backend
$env:Master__Repositories__deploy__Workspace = "shop"             # tasks on deploy run inside the workspace
```

A task on the root runs in its workspace with the members it names, or the default ones, plus every member their
tests need; a task on a member whose catalog entry names a workspace runs there with that member; any other task
works on its repository alone. The worker must serve every repository of a task. Its working copy has the root's
worktree on top and each member's inside it, each on the task's branch in that repository; the prompt says which
members are there and which are not, and the agent commits in each repository it changes. Every repository whose
branch moved is pushed. By hand, members and base branches other than the catalog's are given like this (branch
names likewise, under `branches`):

```shell
curl -X POST http://localhost:5080/tasks -H "Content-Type: application/json" \
  -d "{\"repository\":\"shop\",\"title\":\"Show order totals\",\"description\":\"\",\"members\":[\"backend\"],\"baseBranches\":{\"backend\":\"feature/totals\"}}"
```

What a session may do (allowed tools, permission mode, model, environment variables) is under `Agent` in the worker's
settings; files that still have these under `Sidecar` keep working. A session may take 500 turns and cost $100 (`Sidecar:MaxTurns`, `Sidecar:MaxBudgetUsd`, to be set
in the worker's settings file to change them): ceilings against a session that runs away, not a budget for a task. The agent runs without anyone to approve a request, so whatever is not allowed there is refused:
by default it may edit files and run any command in Bash or PowerShell, which it needs to commit, build and test.
What keeps it in bounds is the account it runs as, without administrator rights on an installed worker.

### Sessions in herdr terminals

With `Agent:Runtime` set to `Hc` in the worker's settings, sessions run as Claude Code in terminals of
[herdr](https://herdr.dev), in the space "Agent tasks" with a tab per task (names the [panel](#projects-panel-in-herdr) below gives them): watch them there, answer the agent's questions and
permission requests, or take over. The machine needs `hc` and `claude` on its PATH, and the worker has to run as the user
whose Herdr is to show the terminals, so the installed service, with its account of its own, is no use for this: install
[a worker in herdr](#a-worker-in-herdr) instead.
The agent then has that user's access to files. What this mode lacks is in [wiki/hc-runtime.md](wiki/hc-runtime.md).

### Projects panel in Herdr

A panel for the Herdr app lists your projects with their workspaces and the sessions open in each; `+` opens a new Claude
Code session, whose tab is named after its first message. With the app running:

```shell
pwsh deploy/install-herdr-mod.ps1
```

List the projects in `~/.config/herdr-app/projects.json`, as in [herdr/projects.example.json](herdr/projects.example.json):
`folder` is where sessions start, `repository` and `members` are names from the master's catalog. The panel shows changes to
the file within seconds. It comes in a layout of its own, `projects`; `ctrl-shift-l` switches between layouts.

"Overview" at the top of the panel opens a tab with the agents' sessions of every connected machine, those waiting for you
first, and a board of the master's tasks. A click on a card opens the agent's terminal, or the pull request or the task's
page once the terminal is gone. `+` adds a draft; "Write spec" on a draft opens a Claude Code session that works out its
spec with you (it needs the `orchestrate` skill); a task in review can be accepted, sent back or declined there. The board
talks to the master on this computer, `http://localhost:5080`.

### Repository hooks

A repository tells workers what working on it needs with scripts under `.agentswarm/hooks/`, named after the event
they handle. The one there is so far, `.agentswarm/hooks/provision-worker.ps1`, installs what the repository needs on
the worker's machine: SDKs, package managers, tools. Before a session starts, the worker runs it for each repository
of the task's working copy, in PowerShell 7 (`pwsh -NoProfile -NonInteractive -File`), in the repository's worktree,
with `AGENTSWARM_REPOSITORY` and `AGENTSWARM_TASK_ID` set.

- The hook is read from the base branch, never from the task branch, so only what was merged runs on the machine.
- It runs when the worker first meets it and again whenever it changes; write it so that running it twice does no
  harm.
- It runs under the worker's own account, without administrator rights, one hook at a time. An installed worker is a
  service, where winget does not work: install into user folders, through installers that support it
  (`dotnet-install.ps1`, `uv`, `npm`) or from direct downloads. Folders the hook adds to the user's or the machine's
  PATH reach the agent without a restart.
- If it exits with an error or runs longer than `Worker:HookTimeout` (5 minutes), the task fails before its session
  starts, with the end of the hook's output as the reason. The full output of the last run is in
  `<WorkspaceRoot>/hooks/<repository>/provision-worker.log`.

What needs administrator rights (programs for the whole machine, a group for the worker's account) is outside the
worker's reach, and outside its installer too, which knows nothing of repositories. A repository describes it in a
script that an administrator runs once on each worker, and again when it changes. This repository's is
`.agentswarm/setup-worker.ps1` (the .NET SDK, PowerShell 7, Docker Desktop and uv for the machine, and the worker
service in `docker-users`):

```powershell
pwsh .agentswarm/setup-worker.ps1
Restart-Service AgentSwarm-Worker
```

Docker Desktop runs only while its user is signed in to Windows; until then the tests that start containers fail for
the agent too.

## Preparing a machine

The installers below get programs through winget, which some editions of Windows, such as LTSC, come without. This
installs winget, Git for Windows and PowerShell 7 for all users of a machine, whichever of them it lacks. Run it as
administrator, in the Windows PowerShell that every machine has:

```powershell
powershell -ExecutionPolicy Bypass -File deploy/install-prerequisites.ps1   # on that machine
pwsh deploy/install-prerequisites.ps1 -Target admin@laptop                  # or from here, over SSH
```

It restarts the machine's SSH server after installing Git or PowerShell; programs already running there find them only
once restarted. A user who already has a profile may have to sign in again to get winget, but not the other two.

## Installing the master on Windows

The master node installs as two Windows services, NATS and the master, from a build of this repository. In
PowerShell 7 as administrator:

```powershell
pwsh deploy/publish.ps1          # self-contained build into artifacts/publish
pwsh deploy/install-master.ps1   # installs the NATS server through winget, registers and starts both services
```

Every build carries a version of its own, which `publish.ps1` works out with GitVersion (a local .NET tool,
`.config/dotnet-tools.json`) from the history alone, with no tags (`GitVersion.yml`): every commit on `master` raises
it, `feat:` the minor number, `!:` or `BREAKING CHANGE:` the major one, any other type the patch number, and a build of
another branch is a pre-release of the next version. It needs the full history, not a shallow clone. The nodes carry it
as their product version, with the commit after a `+`; the installers print it, the master serves its own at
`GET /version` and shows it in the web UI's header, and each worker's on its card, in red when it differs from the
master's.

The programs go to `C:\Program Files\AgentSwarm`, the data and the settings to `C:\ProgramData\AgentSwarm`. The
master's settings are in `C:\ProgramData\AgentSwarm\Master\appsettings.json`, written once with an empty catalog and
readable only by the service and administrators, since they hold the forge token: fill in `Repositories`,
`Workspaces` and `Forges` as described above (as JSON rather than environment variables) and restart the service with
`Restart-Service AgentSwarm-Master`. The installer waits for `http://localhost:5080/health`; the web UI is at
`http://localhost:5080/`.

Running the installer again upgrades the programs and keeps the data and the settings. `-Uninstall` removes the
services and the programs, `-Uninstall -RemoveData` the data and the settings too; the NATS winget package stays.
Both services listen on localhost only; a worker on another machine reaches them through an SSH tunnel
([A worker in herdr](#a-worker-in-herdr)). NATS logs to
`C:\ProgramData\AgentSwarm\NATS\nats.log`, the master to the Application event log (warnings and errors).

## Installing a worker on Windows

A worker installs as the Windows service `AgentSwarm-Worker` on the master's machine, from the same build. In
PowerShell 7 as administrator, with the master installed and running:

```powershell
pwsh deploy/publish.ps1                                          # if not built yet; builds the sidecar's sources too
pwsh deploy/install-worker.ps1 -AnthropicApiKey "<Claude API key>"
# or, to work on a Claude subscription: make a token with `claude setup-token`, valid for a year, and
pwsh deploy/install-worker.ps1 -ClaudeOAuthToken "<subscription token>"
```

The installer:

1. Installs through winget what is missing from the machine's PATH: Git for Windows (the agent needs its Git Bash)
   and PowerShell 7 for the repository hooks, and uv, which only the installer uses.
2. Copies the worker to `C:\Program Files\AgentSwarm\Worker`, and the sidecar to `...\Sidecar` with a Python and an
   environment of its own, prepared by uv from the sidecar's lock file.
3. Creates the machine's SSH key in `C:\ProgramData\AgentSwarm\Worker\ssh` and prints its public half.
4. Writes the settings to `C:\ProgramData\AgentSwarm\Worker\appsettings.json`: the worker's id (the computer's
   name, or `-WorkerId`), the paths, the key, the sidecar and the API key or subscription token.
5. Starts the service and waits until the worker shows up in the master's `GET /workers`.

The service runs as the virtual account `NT SERVICE\AgentSwarm-Worker`, without administrator rights; the agent and
the hooks run commands as that account, with its profile in `C:\Windows\ServiceProfiles\AgentSwarm-Worker`. Only the
service and administrators can read the settings and the key.

Then:

- Add the public key to the forge account the worker pushes as, a machine user with write access to the
  repositories.
- List the catalog repositories the worker serves under `Worker:Repositories` in its settings, each as `{}` to use the
  machine's key, and restart it with `Restart-Service AgentSwarm-Worker`.

Running the installer again upgrades the programs and keeps the data, the key and the settings; `-AnthropicApiKey` or
`-ClaudeOAuthToken` replaces whichever of the two the settings held. `-Uninstall` removes the service and the programs; `-Uninstall -RemoveData`
removes the data, the key and the settings too. The working copies, the cached clones and the hooks' logs are under
`C:\ProgramData\AgentSwarm\Worker\workspaces`; the worker logs to the Application event log.

A variable the worker and everything it runs (the hooks, the agent's commands) should see goes into the service's own
environment, once: running the installer again keeps it. For example, with Docker Desktop, whose pipe only its own
user may open, expose its daemon on `tcp://localhost:2375` in its settings and point the worker there:

```powershell
$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\AgentSwarm-Worker'
Set-ItemProperty $key Environment (@((Get-ItemProperty $key).Environment) + 'DOCKER_HOST=tcp://localhost:2375') -Type MultiString
Restart-Service AgentSwarm-Worker
```

## A worker in herdr

A worker that runs its sessions in herdr terminals belongs to the user whose herdr shows them. It installs without
administrator rights or a service, on this machine or over SSH on another one, and is started and closed by hand. On
the worker's machine that user needs Git for Windows, PowerShell 7, herdr-core and Claude Code as `claude.exe` (its own
installer, not npm's); [Preparing a machine](#preparing-a-machine) installs the first two. For another Windows machine,
reachable by SSH with a key and added with `hc machine add`:

```powershell
pwsh deploy/publish.ps1                                                                       # if not built yet
pwsh deploy/install-herdr-worker.ps1 -Target agent@laptop -Repositories test-repo             # without -Target: here
```

The installer asks for a Claude subscription token (`claude setup-token`) while the worker's settings,
`%LOCALAPPDATA%\AgentSwarm\Worker\appsettings.json` on its machine, hold none. Add the public key it prints to the forge
account the worker pushes as.

Start the tunnel in a terminal here and the worker in one there; `Ctrl+C` closes either:

```powershell
pwsh deploy/connect-worker.ps1 -Target agent@laptop                        # here: NATS and the forge's SSH, reconnects
pwsh -NoProfile -File "$env:LOCALAPPDATA\AgentSwarm\Worker\start.ps1"      # there, in a herdr space of that machine
```

A task the worker was running when it closed goes on when it starts again. Running the installer again, with the worker
closed, upgrades it and keeps the settings. `-Uninstall` removes the program and the settings, so that the next install
asks for a token again and needs `-Repositories`; the SSH key and the data go only with `-Uninstall -RemoveData`.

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
