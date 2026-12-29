# Skipestro

A master node schedules coding tasks onto worker nodes; each worker runs a session of a coding agent, such as Claude Code, for the task in a
git worktree and reports its progress, result and cost back over NATS JetStream. What it does today: a master and
workers on one machine, tasks from issues on Forgejo or GitHub or entered by hand, single repositories and workspaces of several,
pull requests followed through review to the merge, questions from the agent answered in its terminal, a board in Herdr that follows
the tasks and starts failed ones again, and scripts that install the master as a Windows service and workers for a user
of theirs, with repositories provisioning workers through hooks. How it works and why is in [wiki/](wiki/INDEX.md); work
still to do is in the issues, ideas not yet decided on the Roadmap page of the wiki beside them.

## Layout

| Path | What it is |
|---|---|
| `src/Skipestro.Contracts` | Message envelope, message types and NATS subjects shared by master and worker |
| `src/Skipestro.Messaging` | SQLite storage, transactional outbox and inbox, NATS publishing and consuming |
| `src/Skipestro.Master` | Master: task API, worker registry, scheduler, worker event handling |
| `src/Skipestro.Cli` | The `skipestro` command, which sets up the catalog and workers on other machines |
| `src/Skipestro.Worker` | Worker: git worktrees, sessions in herdr terminals, task execution |
| `tests/` | .NET tests, including full-cycle tests with a fake herdr-core |
| `compose.yaml` | Local NATS server with JetStream |
| `deploy/` | Scripts that build the nodes and install them on Windows |

## Prerequisites

- .NET 10 SDK
- Docker (for the local NATS server and the tests that need one)
- Git
- For real agent runs, `hc` ([herdr](https://herdr.dev)) and `claude` on the PATH, the agent set up on the worker
  (`Agents__claude__Command=claude`), and a way for it to sign in to Claude: an API key in `ANTHROPIC_API_KEY`, a subscription
  token from `claude setup-token` in `CLAUDE_CODE_OAUTH_TOKEN`, or `claude` signed in to a subscription as the user
  the worker runs as. The worker tells the master its agents when it registers; one whose program or credentials
  are missing says why in `GET /workers` and is given no tasks. An API key wins over a token, which wins over a stored sign-in.
- For runs on a model of your own, Qwen Code 0.31 or later (`npm install -g @qwen-code/qwen-code`) as the agent `qwen`:
  `Agents__qwen__Command` with the path of its `cli-entry.js`, `Agents__qwen__Model` with the model's name and
  `Agents__qwen__Environment__OPENAI_BASE_URL` with the address of an OpenAI-compatible server, such as
  `http://localhost:8080/v1`; `OPENAI_API_KEY` beside it if the server asks for a key.

## Running locally

Start NATS:

```shell
docker compose up -d
```

The master keeps the repository catalog: the name tasks refer to, the URL workers clone from and push to, and
the base branch task branches start from. Start it and add an entry; its API listens on `http://localhost:5080`:

```powershell
dotnet run --project src/Skipestro.Master
```

```powershell
dotnet run --project src/Skipestro.Cli -- --key-file src/Skipestro.Master/data/access/api-key repository add app --url ssh://git@forge.example/team/app.git --base main
```

Whoever calls the master has to send its [key](#the-key-of-the-api). This master made its own beside its database; that of an installed one is found
without `--key-file`.

[Installed](#installing-the-command), that program is on the PATH as `skipestro`, as which it goes here from now on. `skipestro repository`, `skipestro workspace`,
`skipestro project` and `skipestro forge` each `add`, `list`, `edit` and `remove`; at a terminal they ask for what is not given, and `--help` tells the options.
The catalog is in the master's database and changes while it runs. What unfinished tasks need cannot be removed. The commands use the API: `GET /catalog`, and
`PUT` and `DELETE` on `/repositories/<name>`, `/workspaces/<name>`, `/projects/<name>` and `/forges/<name>`, an entry always as a whole. A catalog in the settings (`Master:Repositories`, `Master:Workspaces`, `Master:Forges`), where it used to be, is taken over at the first start
with one and not read again; take it out of there then, the tokens above all.

Task branches are named once, when a task is created, from a template: `Master:BranchTemplate`
(`agent/{issue}-{slug}` in `appsettings.json`), or a repository's own (`skipestro repository edit app --branch-template "feature/{issue}-{slug}"`). A template takes `{issue}`
(the issue number), `{slug}` (the title in lower-case Latin letters and digits, joined by hyphens, at most 40
characters), `{taskId}`, `{shortId}` (the id's first eight characters) and `{repo}`. When the template gives no
usable name (the task has no issue, the title is mostly not in Latin letters, the name is longer than 100
characters, refused by git or another task's branch in the repository), the branch is called `agent/{issue}-{slug}-{shortId}`, without the
parts the task has none of, and the task's log says why. To choose a name yourself, give `branches` in `POST /tasks` or the MCP
`create_task` and `queue_draft`; one that git refuses or another task has is refused with the reason.

The worker takes tasks on everything in the catalog, unless `Worker:Repositories` or `Worker:Workspaces` limit it to some of it. Tell it how it reaches the
repositories. The machine's SSH key in
`Worker:SshKeyPath` serves every repository that names no key of its own; a repository's `SshKeyPath` overrides it,
and an empty one means none, for a remote git can reach on its own (e.g. a local path). A repository named there is one the worker is limited to, each alone:

```powershell
$env:Worker__SshKeyPath = "C:\keys\worker_key"
$env:Worker__Repositories__app__SshKeyPath = ""   # a key of its own, none (empty), or left out for the machine's
dotnet run --project src/Skipestro.Worker
```

Workspaces it is limited to ([Workspaces](#workspaces)) are listed apart, in `Worker:Workspaces`; their repositories need no entry of
their own unless one has a key of its own.

The worker registers with the master, then waits for tasks. It keeps one bare clone per repository under
`src/Skipestro.Worker/data/workspaces/cache` and gives each task a worktree under `.../tasks/<task id>` on the task
branch the master named, started from the fresh base branch. The agent commits its own work; if it leaves changes
uncommitted, the worker asks it once more to commit them, and fails the task if they remain. After the run the
worker pushes the task branch, and only it: a history the agent rewrote, such as a rebase onto the base branch,
replaces the pushed one with `--force-with-lease`, so a task branch someone else moved is never overwritten.

Follow and control tasks in the [overview in Herdr](#projects-panel-in-herdr), through the MCP server at
`http://localhost:5080/mcp` from an agent such as Claude Code, or with the API; the master has no pages of its own. All
of it listens on localhost only and asks for the master's [key](#the-key-of-the-api). A task's log, with what the agent said, the tools it called and the
master's own steps, comes with `GET /tasks/<id>` and the MCP tool `get_task_log`. Each finished run of a task is kept
with what its agent said at the end: `GET /tasks/<id>` lists them, `GET /tasks/<id>/runs/<number>` and the MCP tool
`get_task_run` show one with its whole report.

Tokens are counted per model response as the sessions run; their cost comes from the price table
in `Master:Pricing` (US dollars per million tokens of input, cache write, cache read and output, by model id), so
on a subscription it shows what the tokens would have cost, and a model missing there counts its tokens only.

### Tasks from Forgejo and GitHub

The master takes tasks from the issues of a forge and opens a pull request for each. It acts as a bot user of its own, or on GitHub as an app (below).
For a user, create one, give it write access to the repositories, create an API token for it, and give each worker's SSH key
write access, as the workers clone and push over SSH: as the key of a machine user with write access, or as a deploy key per repository
(GitHub takes a key for one repository only, so with several there it has to be the bot's own).

The token needs, on Forgejo, the scopes `read:user` (for the list of repositories it can write to), `write:issue` and `write:repository`; on
GitHub it is a classic personal access token with the scope `repo`. A fine-grained one does not do for a repository the bot is only a
collaborator of. The bot has to accept GitHub's invitation to the repository first.

A GitHub App takes no account and no e-mail address of its own, has rights to the chosen repositories only, and its tokens last an hour. Make one under
*Settings → Developer settings → GitHub Apps* of the account the repositories are of: no webhook, the repository permissions *Contents*, *Issues* and
*Pull requests* with *Read and write*. Then generate its private key, a `.pem` file, and install the app for the repositories. The master uses an app that
is installed for one account only. Its repositories are cloned and pushed over HTTPS, and the workers need no keys let in: the master gives a worker
a token for the repository of its task, which ends within an hour. If the agents are to change files under `.github/workflows`, the app also needs *Workflows* with *Read and
write*; GitHub refuses such a push without it. A right added later has to be accepted for the installation too.

A repository of the app that is in the catalog with an SSH URL goes on over SSH with the workers' keys. To move it, change its URL as below. A task keeps the
URL it was given to its worker with, also when a review sends it back, so take the deploy keys out on GitHub only once the tasks from before are done:

```shell
skipestro repository edit app --url https://github.com/team/app.git
```

Then tell the master about the forge and put the repository on it:

```powershell
skipestro forge add forgejo --type forgejo --url https://forgejo.example/    # asks for the token and whom commits are by
skipestro forge add github --type github --url https://github.com/           # or a GitHub Enterprise Server
skipestro forge add github --type github --url https://github.com/ --app-id 123456 --app-key-file C:\path\app.pem    # as an app
skipestro repository add                                      # choose from those the master can write to
skipestro repository add app --project team/app               # or name one
```

The clone URL and the base branch are the forge's unless given. `repository add` then tries from every worker's machine whether its worker gets at the
repository and, over SSH, may push to it, and shows the key that has to be let in where it does not; `skipestro repository check app` tries again.
For a repository of a GitHub App it tells whether GitHub gives the master a token and whether the workers' machines reach GitHub.

The agents' commits are by the name and e-mail address given with the forge (`--author-name`, `--author-email`). The forge goes by the address alone in telling whose a commit is, so it should be one of the bot's account; anything else is shown without a
profile. On GitHub that is an address added to the account, or, to give away none, the one GitHub makes: `<id>+<login>@users.noreply.github.com`,
where `https://api.github.com/users/<login>` tells the id. The login of an app is `<app>[bot]`, with the name from its address on GitHub, and the id is under
`https://api.github.com/users/<app>%5Bbot%5D`; the app's own id does not do. `skipestro forge edit` changes them. A forge added before they were asked for has none, and its
commits are by `skipestro@localhost` until then; `skipestro forge list` shows it.

The token, or the app's key, is kept encrypted for the account the master runs as, and never shown again; the `.pem` file is not needed any more.
`skipestro forge edit` takes another, also a key in place of a token. A master on Linux cannot keep it: there the forge goes into the
settings (`Master:Forges:forgejo:Url`, `:Token`, `:AuthorName` and `:AuthorEmail`; for an app its id in `:AppId` and the text of its key in `:Token`), where the address and the token stay.

The master takes no issue by itself unless `Master:ImportLabel` names a label, `agent` for example. Each open issue with that label then becomes a
draft (see *Drafts* below), once, and waits there until somebody queues it; whom it is assigned to does not matter. Any other open issue is taken on request: tell
an agent with the MCP server its address or number (`import_issue`), or

```shell
curl -H "$AUTH" -X POST http://localhost:5080/tasks/import -H "Content-Type: application/json" -d "{\"issue\":\"https://forgejo.example/team/app/issues/7\"}"
```

where `{"issue": "7", "repository": "app"}` does as well. The task's state lives in the
master and is shown in the overview in Herdr; nothing of it is written on the issue, which others may read. The pull request says `Closes #<issue>`, so
merging it closes the issue and ends the task. A review that requests changes, by someone with write access, sends its comments to the same agent session, which pushes to the
same pull request; closing the pull request without merging cancels the task. A failed or cancelled task is
started again from the master, with the button in the overview or `curl -H "$AUTH" -X POST http://localhost:5080/tasks/<id>/retry`,
as a new session that starts from what earlier attempts pushed; a note typed there (or
`-H 'Content-Type: application/json' -d '{"message":"..."}'`) is added to that session's prompt. Closing the issue
cancels the task. Issues are polled every minute and pull requests every two
minutes (`Master:IssuePollInterval`, `Master:PullRequestPollInterval`).

The master sends the author of commits with each task and the worker writes it into the repository's cached clone, with its id added to the name, as in
`Skipestro bot [worker-1]`; it needs no settings for it. Commits in a
repository that is not on a forge are by `Skipestro [<worker id>] <skipestro@localhost>`. To have the task
branches go away once their pull requests are merged, turn on *Delete pull request branch after merge by default*
(on GitHub *Automatically delete head branches*) in each repository's settings.

The task works on the issue's repository. A label puts it elsewhere: `repo:backend` on that repository
(`Master:RepositoryLabelPrefix`), `workspace:shop` on a whole workspace with the issue's repository in it
(`Master:WorkspaceLabelPrefix`, see *Workspaces* below). With a label that names nothing there is, or with several, the draft
says why and cannot be queued as it stands until the labels are right. Each changed repository gets its own
pull request; every one links the issue and the task's other pull requests. The task is done once all of them are
merged, and the master then closes the issue itself. Reviews on any of them go back to the same session, grouped by
repository; one closed without merging cancels the task, whose error says which were merged already.

A task runs on the agent `Master:DefaultAgent` names (`claude` unless set) or on the one it asks for: `agent` in
`POST /tasks` and in the MCP tools `create_task` and `queue_draft`. It waits for a worker
that has the agent, and stays with that agent afterwards, also when it is started again.

A label such as `model:haiku` on the issue picks the model its task runs on (`Master:ModelLabelPrefix`): an alias
Claude Code knows (`haiku`, `sonnet`, `opus`) or a full model id. A task that names none runs on
`Master:WorkspaceModel` if it is on a workspace, else on
`Master:DefaultModel`, and without those on the worker's `Agents:claude:Model` or Claude Code's default. The
master's defaults are for the default agent alone; another one runs on the `Model` of its settings on the worker. The model is not
checked in advance: a name Claude Code does not know fails the task. A rule of thumb: Haiku for simple changes that
need no design decisions (its label set by hand), Sonnet as the default, Opus for work across a workspace.

A worker that is gone for good is taken out of the swarm with `curl -H "$AUTH" -X DELETE http://localhost:5080/workers/<id>`:
its running tasks go to other workers, which continue from the pushed branches in a new session.

### The key of the API

The API and the MCP server answer only who sends the master's key as a bearer token; only `GET /health` and `GET /version` need none. The key is in
`C:\ProgramData\Skipestro\Access\api-key`, which administrators and whoever installed the master can read. The user of a worker on the same machine
cannot, so an agent does not get at the API. `skipestro master install --user <name>` lets another person in as well.

The `skipestro` command and the panel in Herdr read the file themselves. Claude Code gets the header from the command, so that the key is in no settings file:

```powershell
claude mcp add-json skipestro '{"type":"http","url":"http://localhost:5080/mcp","headersHelper":"skipestro mcp-headers"}' -s user
```

For calls by hand, as further down, in Git Bash:

```shell
AUTH="Authorization: Bearer $(cat /c/ProgramData/Skipestro/Access/api-key)"
```

For another key, remove the file and restart the service `Skipestro-Master`, as an administrator.

### Keys for NATS

An installed NATS server lets in only nodes with a key of their own. The master, the `skipestro` command and every worker make theirs themselves, and
`skipestro worker add` tells the master the public half of a worker's; there is nothing to copy by hand. A worker may then send its own messages and
read its own commands and the releases, no more. `skipestro components` uses `C:\ProgramData\Skipestro\Access\nats-components.key`, which the same people can read
as the key of the API. The server of `compose.yaml` asks for no keys.

An installation whose NATS lets everybody in yet, or whose workers have no keys, is brought there in this order, so that no worker is locked out:

1. Run `skipestro upgrade`, and wait until the workers are at its version, with which they make their keys.
2. Run `skipestro worker add user@host` for every worker, which may go on running.
3. Run `skipestro master install`. From then on NATS asks for keys.

A worker that was off meanwhile comes too late to update itself: `skipestro worker stop <id>`, then `skipestro worker add user@host --autostart`, which installs the
new version and hands over its key. If a worker's key may be known to others, close the worker, remove `data\nats.key` in its folder, start it, which makes
another that NATS does not know yet, and run `skipestro worker add` again.

A worker's agent runs as the worker's user and can read its key, so it can pass itself off as that one worker.

### Tasks by hand

Create a task and follow it:

```shell
curl -H "$AUTH" -X POST http://localhost:5080/tasks -H "Content-Type: application/json" \
  -d "{\"repository\":\"app\",\"title\":\"Add a CONTRIBUTING.md\",\"description\":\"Describe how to build and test.\",\"model\":\"haiku\"}"
curl -H "$AUTH" http://localhost:5080/tasks
curl -H "$AUTH" http://localhost:5080/tasks/<task id>
```

A task goes `Queued` → `Assigned` → `Running` → `InReview` → `Done` (or `Failed`, `Cancelled`, from which
`POST /tasks/<task id>/retry` queues it again, with an optional `{"message": "..."}` for the agent); the details include the repositories
of its working copy, the pushed branch and commit per repository, the model (null for the default), the session id,
tokens, cost and the recorded events. `model` is optional, as for issues.

### Drafts

A draft is a task not ready for an agent yet: no worker gets it. Add `"draft": true` when creating a task, which then
needs no description, or have it made of an issue, by a label or on request (see *Tasks from Forgejo and GitHub* above). Work out its spec with "Write spec" in the overview, or queue it with

```shell
curl -H "$AUTH" -X POST http://localhost:5080/tasks/<id>/queue -H "Content-Type: application/json" -d "{\"title\":\"Add a file\",\"description\":\"The spec.\"}"
```

whose body may also give `repository` or `workspace`, `baseBranches`, `branches` and `model`; what is left out stays as the draft has it.
The draft of an issue needs both `title` and `description`, so that no agent gets a text its author changed after you read it; any other
is queued without a body too. The draft of an issue follows what is changed there and goes when the issue is closed. One that is deleted does not
come back, though its issue still has the label, unless it is asked for.

### Reviewing a task

A task in review is decided on with its pull requests on the forge, or without leaving the master, beside its changes in
Herdr or with the API. A task that needed no changes, such as a question or an investigation, comes to review with its
agent's report instead: "View report" in Herdr shows it.

- **Accept** (`POST /tasks/<id>/accept`) merges its pull requests, each the way its repository merges by default, and
  the task is `Done`. If one cannot be merged, for a conflict say, the answer tells why and the task stays in review.
- **Send back** (`POST /tasks/<id>/send-back` with `{"message": "..."}`) gives the remarks to the same agent session
  and leaves them as a comment on the pull requests.
- **Decline** (`POST /tasks/<id>/decline`, optionally with `{"message": "..."}`) closes the pull requests without
  merging and cancels the task.

### Talking to the agent

A click on a task in the overview opens the conversation with its agent: what it says as it says it, its tool calls, and the comments on the pull requests.
What you write there reaches the agent while it works (Claude Code reads it after its turn, Qwen Code before its next step). For a task that is in review or
stopped you are asked first, as the message sets the agent to work again. Tick the comments that are to go along with the message. One tick beside it means that the
master has it, two that the agent has read it. Questions of the agent itself are answered in its terminal.

### Stopping a task

A queued, assigned or running task can be stopped with the **Stop** button in the overview or its conversation, or with
`curl -H "$AUTH" -X POST http://localhost:5080/tasks/<id>/stop`, without stopping the worker service and the other tasks on it.
The worker cancels the session and pushes nothing: what the agent committed in that run stays in the worker's working
copy. The task is `Stopped` (shown as stopping until the worker confirms), holds no slot and waits on its worker with
no time limit. A stopped task has three ways out, each a button in the overview and in its conversation:

- **Continue** (`POST /tasks/<id>/continue`) carries on in the same session on the same worker, with the working copy
  as it was left; a task stopped before its session started is queued again.
- **Back to the queue** (`POST /tasks/<id>/requeue`) drops the working copy and the session, unpushed commits included,
  and plans the task anew on any worker; what earlier runs pushed stays, and an open pull request stays open.
- **Cancel** (`POST /tasks/<id>/cancel`) drops the working copy; the task stays `Cancelled` until it is started again
  with retry.

### Workspaces

Repositories worked on together form a workspace: a root repository holding what they share (agent instructions,
scripts, docs) with the member repositories in fixed folders inside it. Every repository, the root included, is a
catalog entry of its own; the workspace says where the members go:

```powershell
skipestro workspace add shop                                  # choose them from lists
skipestro workspace add shop --root shop --member backend --member frontend --member deploy=ops/deploy
```

A task is on a repository, which it works on alone, or on a workspace, whose root and members it gets all. For another set of
repositories make another workspace; a repository may be in several. A worker that is limited must be allowed just that: `shop` among its
workspaces gives it no tasks on `backend` alone, and `backend` among its repositories none on `shop`. The working copy has the root's
worktree on top and each member's inside it, each on the task's branch in that repository, and the agent commits in each
repository it changes. Every repository whose
branch moved is pushed. By hand, a workspace and base branches other than the catalog's are given like this (branch
names likewise, under `branches`):

```shell
curl -H "$AUTH" -X POST http://localhost:5080/tasks -H "Content-Type: application/json" \
  -d "{\"workspace\":\"shop\",\"title\":\"Show order totals\",\"description\":\"\",\"baseBranches\":{\"backend\":\"feature/totals\"}}"
```

What a session may do (allowed tools, permission mode, model, environment variables) is under `Agent` in the worker's
settings. By default the agent may edit files and run any command in Bash or PowerShell, which it needs to commit, build
and test; for anything not allowed there it asks in its terminal and waits. Nothing limits how long a session runs or what
it costs: stop its task if it runs away.
What keeps it in bounds is the account it runs as, which should have no administrator rights.

Repositories that use Git LFS are not supported: a task on one fails before its agent starts.

### Projects

A project groups repositories and workspaces for you in the [panel](#projects-panel-in-herdr), and changes nothing for tasks and workers. Something may be in several projects or in none:

```powershell
skipestro project add "Online shop"                           # choose from lists
skipestro project add "Online shop" --workspace shop --repository backend --repository frontend
```

A repository or workspace removed from the catalog leaves its projects too.

In the panel "+ New project" does the same, and adds repositories to the catalog from your folders: it takes the address from `origin`, and the name, the
base branch and the forge from the master, all of which you can change. Workers may need another address than you: with a GitHub App they get tokens only over
HTTPS, so take the forge's where it is offered. A right click on a project's name changes or removes it.

### Components

A worker tells the master its components: its agents, the tools it has and its platform (`windows` or `linux`, `x64` or
`arm64`). `GET /workers` lists them. A repository or a workspace names those its tasks need, and only a worker that has all of
them ready gets such a task:

```powershell
skipestro repository edit app --require windows               # any task with app in its working copy
skipestro workspace edit shop --require docker                # any task on the workspace, beyond what its repositories need
```

A single task can need more: labels such as `requires:gpu` on its issue (`Master:RequirementLabelPrefix`), or `requires` in `POST /tasks` and
in the MCP tools `create_task` and `queue_draft`. They add to what the catalog requires and are read from the issue until its task is queued.

A task no worker is equipped for stays queued and is listed under "Needs your attention" with what each worker lacks.

A tool is a folder in `components\` next to the worker's database (`%LOCALAPPDATA%\Skipestro\Worker\data\components` for an
installed worker; `Worker:ComponentsPath` names another place), called as repositories ask for it, in lower case:

- `component.json`, an object with an optional `description`. With nothing else in the folder the component is always ready, which makes it
  a mere label, such as `net-internal`.
- `check.ps1`, optional, which says whether the component can be used now. PowerShell 7 runs it as the worker's user, and it writes a
  JSON object, all of whose fields may be left out: `version`, `problem` with the reason if it cannot be used, and
  `environment` with variables for the sessions and the repository hooks. `Hc:Environment` in the worker's settings wins over these.
- `icon.svg`, optional, up to 32 KB, for lists of workers. It is drawn in one color whatever its own are, so what is to stand out in it has
  to be a hole.
- `usage.md`, optional, tells agents what they cannot see for themselves, such as the variable with the tool's path or the options it
  needs. Keep it concise: it is loaded into every session on the worker, whether or not the task uses the tool.

```powershell
$version = docker version --format '{{.Server.Version}}'
if ($LASTEXITCODE -ne 0) { @{ problem = 'Docker does not answer' } | ConvertTo-Json; return }
@{ version = $version } | ConvertTo-Json
```

A check that fails, answers anything else or takes longer than `Worker:ComponentCheckTimeout` (30 seconds) leaves the component not
ready. The worker checks its agents and components when it starts and every `Worker:ComponentCheckInterval` (5 minutes).

Components are kept in a folder of their own, best a git repository, and published for all workers through the master's NATS:

```powershell
skipestro components publish D:\my-components   # signs them and replaces all that were published
skipestro components list
```

The first time this makes the key they are signed with, `~\.skipestro\component-key.pem`: keep it safe, as whoever has it can run
programs on your workers. Components signed by somebody else are refused until you trust their public key with
`skipestro components trust <file>`. Beside the description, `component.json` can name parameters a person sets for each worker:

```json
{
  "description": "Qwen Code",
  "parameters": {
    "model": { "description": "Name of the model", "setting": "Agents:qwen:Model" },
    "key": { "description": "Key of the server", "secret": true, "optional": true, "setting": "Agents:qwen:Environment:OPENAI_API_KEY" }
  },
  "detect": ["Agents:qwen"]
}
```

A parameter may have a `default`; `setting` is where its value goes in the worker's settings, which a `secret` needs. `detect` names
settings that show that a worker has the component already; they go with it when it is removed.

What a worker is to have stands in its description, `~\.skipestro\workers\<id>.json` of whoever sets it up. `skipestro worker add`
writes it, `skipestro worker export <id>` does so for a worker from before:

```json
{
  "target": "agent@laptop",
  "repositories": ["app"],
  "workspaces": ["shop"],
  "components": { "docker": {}, "qwen": { "model": "qwen3-coder" } }
}
```

With neither repositories nor workspaces it takes tasks on everything in the catalog, also on what is added later. Limit a worker that is not to see all code, or
that is there to try something; what a repository needs of a machine belongs into its [required components](#components) instead.

```powershell
skipestro worker edit laptop      # choose its repositories, workspaces and components from lists, then apply
skipestro worker plan laptop      # what differs between the worker and its description
skipestro worker apply laptop     # installs, changes and removes what differs; asks for secrets and keeps them on the worker alone
```

`apply` closes the worker meanwhile and starts it again. A worker with a task is left alone unless you add `--now`; the task then goes
on afterwards. A component goes from the worker with its line in the description: its data stays unless you add `--purge`, and one
that was there before Skipestro installed it only loses its settings. `--renew-secrets <component>` asks for new secrets. A new
version that was published reaches a worker with the next `apply`.

For this a component's folder may hold further scripts for PowerShell 7. They run in the component's folder on the worker, as its user;
`parameters.json` there has the parameters but for the secrets. The folder is replaced with each version, so keep nothing in it.

- `install.ps1` installs the component or brings it up to date, and has to bear being run again. It may write `settings.json` with settings
  for the worker, such as `{ "Agents": { "qwen": { "Command": "..." } } }`; they go with the component, and `null` takes a setting out. Exit
  code 10 says that an administrator has to run `install-admin.ps1` first.
- `install-admin.ps1` is what needs an administrator. `apply` then tells the command to have it run:
  `skipestro components prepare <component> --worker <id> --target <administrator>@<machine>`.
- `uninstall.ps1` takes the component off again; `SKIPESTRO_PURGE` is `1` if its data is to go too.
- `run.ps1` runs as long as the worker does. It writes one line once it is up, for which the worker waits up to a minute, and has to end when
  its input is closed.

### Sessions in herdr terminals

Sessions run in terminals of [herdr](https://herdr.dev), in the space "Agent tasks" with a tab per task
(names the [panel](#projects-panel-in-herdr) below gives them): watch them there, answer the agent's questions and
permission requests, or take over. While the agent waits for an answer its task stays `Running` and is listed under
"Needs your attention" on the [overview](#projects-panel-in-herdr), and the worker takes no other task. The worker has to run as the user
whose Herdr is to show the terminals, and the agent then has that user's access to files. More in
[wiki/hc-runtime.md](wiki/hc-runtime.md).

### Projects panel in Herdr

A panel for the Herdr app lists your projects with their workspaces and repositories and the sessions open on each; `+` opens a new Claude
Code session, whose tab is named after its first message. With the app running, and as the user it belongs to:

```shell
skipestro dashboard install
```

From a clone it is `dotnet run --project src/Skipestro.Cli -- dashboard install`. From then on `skipestro upgrade` brings the panel to newer versions. Its open copies
start anew then, and text not sent yet is lost.

The [projects](#projects) are those of the master's catalog; what is in none is listed under "No project". The first session on a workspace or a repository asks for
your folder of it, which the panel keeps on this computer; a right click changes it. The panel comes in a layout of its own, `projects`; `ctrl-shift-l`
switches between layouts.

"Workers", the last list of the side bar, shows for each worker whether it is online, its version, and its task with the latest event; a click on the
task opens the agent's terminal while there is one. The menu beside the version starts and stops the worker, if the master
knows its machine; a stopped worker's task waits until it is started again. A red `(!)` at
the version tells of a failed update, with the reason in its tooltip, and the menu then offers to try again with "Update". `skipestro dashboard install` adds the list to a layout from before it too.

"Skipestro Dashboard" at the top of the panel, which also tells of a newer version of the master, opens a tab with a
board of the master's tasks. A click on a card opens the conversation with the task's agent, from where its terminal, its pull requests and its issue can be opened; on a draft it opens the issue. A card shows the task's agent, its tokens (in
and out together, cache reads included) and their cost, if the model has a price, then for a task at work how
long its run has been going on, for any other how long ago it changed. Tasks of any project that wait for you, stopped
and failed ones included, are listed above the board with the reason, those in review last.
A task at work or in the queue can be stopped there, a stopped one continued, put back in the queue or cancelled, and a failed or cancelled one started again, with a note for the agent if you like. "Write spec" on a draft opens a
Claude Code session that works out its spec with you (it needs the `orchestrate` skill). A task in review lists
the repositories it changed: "View PR" opens the pull request in the browser, "View diff" a tab with the changes, where
the task is accepted, sent back or declined. The diff comes from a clone of the master's own, so you
need neither a clone nor access to the repository. Press a line of the diff,
or drag over several, to comment on it; "Send back" takes the comments on all
its repositories along to the agent, with any other remarks. Until then they stay on this machine. The board talks to the master on this computer, `http://localhost:5080`.

### Repository hooks

A repository tells workers what working on it needs with scripts under `.skipestro/hooks/`, named after the event
they handle. The one there is so far, `.skipestro/hooks/provision-worker.ps1`, installs what the repository needs on
the worker's machine: SDKs, package managers, tools. Before a session starts, the worker runs it for each repository
of the task's working copy, in PowerShell 7 (`pwsh -NoProfile -NonInteractive -File`), in the repository's worktree,
with `SKIPESTRO_REPOSITORY` and `SKIPESTRO_TASK_ID` set.

- The hook is read from the base branch, never from the task branch, so only what was merged runs on the machine.
- It runs when the worker first meets it and again whenever it changes; write it so that running it twice does no
  harm.
- It runs under the worker's own account, which should have no administrator rights, one hook at a time.
  winget may not work for that account: install into user folders, through installers that support it
  (`dotnet-install.ps1`, `uv`, `npm`) or from direct downloads. Folders the hook adds to the user's or the machine's
  PATH reach the agent without a restart.
- If it exits with an error or runs longer than `Worker:HookTimeout` (5 minutes), the task fails before its session
  starts, with the end of the hook's output as the reason. The full output of the last run is in
  `<WorkspaceRoot>/hooks/<repository>/provision-worker.log`.

What needs administrator rights, such as programs for the whole machine, is outside the worker's reach, and outside its
installer too, which knows nothing of repositories. A repository describes it in a script that an administrator runs
once on each worker, and again when it changes. This repository's installs the .NET SDK:

```powershell
pwsh .skipestro/setup-worker.ps1
```

The tests that start containers also need Docker, a [component](#components) of the worker.

## Preparing a machine

The installers below get programs through winget, which some editions of Windows, such as LTSC, come without. This
installs winget, Git for Windows, PowerShell 7, the Docker client and WSL for all users of a machine, whichever of them it
lacks. Run it as administrator, in the Windows PowerShell that every machine has:

```powershell
powershell -ExecutionPolicy Bypass -File deploy/install-prerequisites.ps1   # on that machine
pwsh deploy/install-prerequisites.ps1 -Target admin@laptop                  # or from here, over SSH
```

A machine others reach over SSH, as the master does a worker's, its own included, needs an SSH server and a user to sign in as.
This sets up both, in PowerShell 7 as administrator on that machine; it asks for the user (`agent`) and for the public key
of the client:

```powershell
pwsh -ExecutionPolicy Bypass -File deploy/setup-ssh-server.ps1
```

From then on SSH lets in only the users it was run for, with a key and never with a password, from the local network. Run it
again for another user, such as the administrator of `-Target`, or for another key. On Windows 10, whose own server is
too old, and where Windows Update is off, it offers Microsoft's package from winget.

`install-prerequisites.ps1` restarts the machine's SSH server after installing programs; those already running there find the new ones only once
restarted. WSL may need a restart of the machine, which the script asks for and leaves to you. A user who already has a
profile may have to sign in again to get winget, but not the rest.

## Installing the command

The `skipestro` command is installed for a person, without administrator rights, into `%LOCALAPPDATA%\Programs\Skipestro\Cli`. In PowerShell 7:

```powershell
pwsh deploy/publish.ps1       # self-contained build into artifacts/publish
pwsh deploy/install-cli.ps1   # puts the command on your PATH
```

`publish.ps1` builds what is in the working folder. To build a branch whatever is checked out, such as `master` right after a merge, name it; it is fetched first:

```powershell
pwsh deploy/publish.ps1 -Ref origin/master
skipestro upgrade             # with that folder as the source in use, see below
```

It runs no tests and does not ask whether CI passed.

Without a clone of the repository, unpack `cli.zip` of a [release](#signed-releases) and run the `install-cli.ps1` in it. `-Releases` names where newer versions
are looked for; by default that is where they were before, and on a new machine nowhere, until
`skipestro source add` names one. From then on the command brings itself to newer versions, and with it the master and the
dashboard in Herdr where they are installed:

```powershell
skipestro versions           # what is installed, and what there is
skipestro upgrade            # to the latest version
skipestro upgrade 0.112.0    # or to another that is no older than the installed one
```

They come from the source in use. A source is a repository on GitHub, or a folder or address with one release, and has a name:

```powershell
skipestro source add ci https://github.com/skipestro/skipestro --prereleases   # without --prereleases only the releases that are none
skipestro source add local D:\Skipestro\artifacts\publish\release   # what publish.ps1 writes; it has to be signed
skipestro upgrade --source local                                    # from there this once
skipestro source use local                                          # or from now on
skipestro source list
```

The panel tells of newer versions from the same source: `skipestro` tells the master when another one is taken into use, and at every upgrade. If several people use the
command, the last one's counts. From a folder the panel tells of none.

If it is cut short, run it again and it goes on. Other people of the machine run it for their own command and dashboard. The master is upgraded only once, and only that
takes an administrator, whom Windows asks for.

### Going back

To try a build and be able to leave it again, make a restore point of the whole swarm on the way. There is one at a time:

```powershell
skipestro upgrade --restore-point   # keeps databases and programs of the master, its workers and this command, then upgrades
skipestro rollback                  # brings all of them, and the dashboard in Herdr, back to that
skipestro restore-point show        # what is kept
skipestro restore-point remove      # frees the space: some 320 MB on the master's machine and 85 MB for every worker
```

It is run on the master's machine by a person whose `ssh` gets to all workers without a password, as `skipestro worker add` needs it. The installed version has to know
restore points already, and master, workers and command have to be at the same one. Neither command begins while a worker has a task or cannot be reached. A rollback
that is cut short goes on when it is run again. The databases it replaces are kept, as `undone-…` beside the restore point, until the next rollback.

Everything since the restore point is lost: tasks, their logs and changes of the catalog. `rollback` lists the tasks before it asks. What does not go back:

- The forge. Pull requests and comments stay, and an open issue whose task is lost becomes a draft again if it has the label of `Master:ImportLabel`.
- Components and settings of workers, and components that were published.
- Working copies of lost tasks, which may stay on the workers.
- A worker added since is closed, and has to be added again.

## Installing the master on Windows

The master node installs as two Windows services, NATS and the master, from a [signed release](#signed-releases) of the version of the
[command](#installing-the-command). It needs PowerShell 7, winget, and Git on the PATH of all users for the diffs it shows ([Preparing a machine](#preparing-a-machine)); Windows asks for an administrator:

```powershell
skipestro master install   # fetches the release, installs the NATS server through winget, registers and starts both services
```

After the first installation, in a new terminal and without administrator rights:

```powershell
skipestro dashboard install                 # the panel in Herdr, see Projects panel in Herdr
skipestro forge add forgejo                 # where issues and pull requests are, if anywhere
skipestro repository add                    # what there is to work on
skipestro components publish <folder>       # the agents and tools for workers, see Components
skipestro worker add user@host              # a worker, see Installing a worker on Windows
skipestro worker start <id>                 # once its SSH key is on the forge
```

A repository or workspace added later is given to a worker that is limited to some with `skipestro worker edit <id>`.

A build that is not signed is installed by the script behind it, `pwsh deploy/install-master.ps1`, as administrator after `deploy/publish.ps1`. It puts no last version back.

Every build carries a version of its own, which `publish.ps1` works out with GitVersion (a local .NET tool,
`.config/dotnet-tools.json`) from the history alone, with no tags (`GitVersion.yml`): every commit on `master` raises
it, `feat:` the minor number, `!:` or `BREAKING CHANGE:` the major one, any other type the patch number, and a build of
another branch is a pre-release of the next version. A build with changes that are not committed also says when it was
built, as in `0.114.0-feat-x.3.wip-20261227-201530`, so that it can be upgraded to from the build before it. It needs the full history, not a shallow clone. The nodes carry it
as their product version, with the commit after a `+`; the installers print it, the master serves its own at
`GET /version` and each worker's in `GET /workers`; Herdr shows both.

The programs go to `C:\Program Files\Skipestro`, the data and the settings to `C:\ProgramData\Skipestro`, which only administrators can look into. The
master's settings are in `C:\ProgramData\Skipestro\Master\appsettings.json`, written once and
readable only by the service and administrators; a change there takes `Restart-Service Skipestro-Master`. The catalog is in its database and
needs no restart. The installer waits for `http://localhost:5080/health`.

`skipestro upgrade` upgrades the programs and keeps the data and the settings; `skipestro master install` repairs an installation. The master is off
for a moment, and the workers go on meanwhile. A version that does not come up gives way to the last one, with the database from before, of which the last two copies are kept
in `C:\ProgramData\Skipestro\Master\backup`. `skipestro master uninstall` removes the services and the programs, with `--remove-data` the data and the settings too;
the NATS winget package stays.
Both services listen on localhost only; a worker on another machine reaches them through an SSH tunnel
([Installing a worker on Windows](#installing-a-worker-on-windows)). NATS logs to
`C:\ProgramData\Skipestro\NATS\nats.log`, the master to the Application event log (warnings and errors).

### Signed releases

`skipestro upgrade` and the workers of a master take only builds that were signed.
Once, on the machine that builds, make the key and commit its public half:

```powershell
pwsh deploy/new-release-key.ps1
```

The private half stays in `~\.skipestro\release-key.pem`; keep a copy, since nodes accept nothing signed with another key.
From then on `publish.ps1` signs what it builds and puts the whole of it into `artifacts/publish/release`.

Every commit on `master` is released by CI once its tests passed: built, signed and published on GitHub as a pre-release. To make it a public release,
take the mark *Set as a pre-release* off it there; the files stay the same. First run the whole test suite on a Windows machine with Docker, as CI leaves out
the tests that need both. The job takes the key from the secret `RELEASE_SIGNING_KEY` of the environment `release`, which only `master` may use:

```powershell
Get-Content ~/.skipestro/release-key.pem -Raw | gh secret set RELEASE_SIGNING_KEY --env release --repo skipestro/skipestro
```

An installed master tells of newer versions from the source `skipestro` uses ([Installing the command](#installing-the-command)). Until it was told of one, its
settings say where to look. That is a repository on GitHub, whose pre-releases count only with `#prereleases`
after its address, or an `https` address that serves the files (`http` on localhost will do). The settings of a master first installed from one name it already:

```json
"Master": { "Releases": { "Source": "https://github.com/skipestro/skipestro#prereleases" } }
```

The master looks there every ten minutes. The dashboard in Herdr shows its version and tells of a newer one; without
Herdr, `GET /update` does. Installing it is for `skipestro upgrade`.

## Installing a worker on Windows

A worker that runs its sessions in herdr terminals belongs to the user whose herdr shows them. It installs without
administrator rights, on this machine or over SSH on another one. On the worker's
machine that user needs Git for Windows, PowerShell 7 and herdr-core; [Preparing a machine](#preparing-a-machine) installs the first two and has a script for the SSH server.
The agents it runs, without which it gets no tasks, are published [components](#components) and so is Docker. For a Windows machine reachable
by SSH with a key, `skipestro worker add` does all of it:

```powershell
skipestro worker add agent@laptop --repository test-repo --component claude   # as the user whose Herdr shows the worker, no administrator
skipestro worker apply <id>                                # brings it to its description, see Components
skipestro worker start <id>                                # has the master start it and keep it running
skipestro worker list                                      # the workers, and the master's tunnels to their machines
skipestro worker stop <id>                                 # closes it until it is started again
skipestro worker remove <id>                               # closes the tunnel; the worker stays installed there
```

It adds the machine to Herdr, lets the master's key in there for port forwarding and for starting and stopping the worker,
has the master open its tunnel to NATS and the forge (`--port` adds ports), installs the worker, and has [NATS let it in](#keys-for-nats).
A new worker's components are chosen from a list unless they are given. It takes tasks on everything in the catalog unless `--repository` and `--workspace` limit it;
`skipestro worker edit <id>` changes all of that later.
Every step is skipped where it is done already, so run it again after a failure, or, with the worker stopped, to change its
settings. The worker's user must not be an administrator there.

The worker is left closed, as its key may have to go to the forge first. `skipestro worker start <id>` has the master start it, `worker add` with `--autostart` does so at once.
From then on the master keeps it running, in a terminal of that user's Herdr: it starts it again after a crash or a
restart of its machine, though not after `worker stop` or Stop on its card. Closed with `Ctrl+C` it comes back as well. One
that does not stay up after five starts is left alone, and its card says so. A task the worker was running goes on when it
starts again.

A worker on the master's own machine is set up the same way, for a user of its own and with an SSH server here
(`deploy/setup-ssh-server.ps1`, [Preparing a machine](#preparing-a-machine)):
`skipestro worker add agent@localhost`. It gets no tunnel, as it reaches everything without one.

To do without the master's hand on it, or to set further options, run the worker's installer itself; an installed NATS server lets it in only after
`skipestro worker add`:

```powershell
pwsh deploy/publish.ps1                                                   # if not built yet
pwsh deploy/install-herdr-worker.ps1 -Repositories test-repo              # or -Workspaces shop; -Target agent@laptop: there
```

The worker's settings are in `%LOCALAPPDATA%\Skipestro\Worker\appsettings.json` on its machine, its agents under `Agents`,
each with its program, model and credentials, which the agent's component puts there. A further setting of Qwen Code, such as the
context size of a model it does not know, goes into `data\qwen\settings.json` beside the worker's settings. Add the public key the
installer prints to the forge account the worker pushes as.

A worker the master does not start is started in a terminal of its machine, best in Herdr; `Ctrl+C` closes it:

```powershell
pwsh -NoProfile -File "$env:LOCALAPPDATA\Skipestro\Worker\start.ps1"
```

After an upgrade of the master it brings the workers it runs to its own version: the new one is fetched and tried on a copy
of the worker's database while the worker works on, then the worker finishes its task and is started as the new version.
`POST /workers/<id>/update` has it not wait for the task, which then goes on after the restart. If
the new version fails its check, the worker goes on as it was. If it does not come back after the change, it stays off; the
list of workers in Herdr says why and offers another try. A copy of the database from before is in `backup\<version>` in the worker's folder.
This takes a [signed release](#signed-releases).

Running the installer again, with the worker stopped, upgrades it by hand and keeps the settings. `-Uninstall` removes the program and the settings, so that the next install
needs `-Repositories` or `-Workspaces`; the SSH key and the data go only with `-Uninstall -RemoveData`. What components installed stays, and
`skipestro worker apply` gives a worker installed again their settings; to be rid of them, take them out with it before.

## Tests

```shell
dotnet test --solution Skipestro.slnx
```

The messaging and full-cycle tests start a NATS container, so Docker must be running. None of the tests call a
model: the worker tests and the full-cycle tests use a fake herdr-core.

## Security

Read [SECURITY.md](SECURITY.md) before you let Skipestro work on what others can write to: it says what an agent can get at and how to
report a vulnerability.

## License

Copyright 2026 Denis Moiseev. Licensed under the [Apache License 2.0](LICENSE); the packages the builds ship with are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
