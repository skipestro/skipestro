# AgentSwarm — Concept & MVP Plan

_As of 2026-12-04._

## Goals and non-goals

AgentSwarm runs coding tasks from a tracker on several Claude Agent SDK workers at once, answers their questions from past decisions, and escalates the rest to a human.

**Goals**

- Pull ready tasks from a pluggable task source (Forgejo issues first, other trackers later) and run each on a worker node.
- One master node owns planning, state and the decision history; workers only execute.
- A worker's question goes to the master: it is answered from a matching past decision or escalated to a human.
- No lost or duplicated work after a crash of a worker, the master or the link between them.
- Every automatic decision is visible to a human and can be overridden.

**Non-goals for the MVP**

- Answering questions automatically from precedent: the MVP records decisions and only suggests matches; a human confirms each answer.
- Telegram, Slack or other human channels: the MVP has a web UI behind an abstraction.
- Task sources and forges other than Forgejo; YouTrack, GitLab and GitHub come in a later integrations stage.
- High availability of the master, multi-tenant use, autoscaling of workers.

## Architecture

One master and N workers, all in .NET; each worker drives Claude Agent SDK sessions through a Python sidecar, and talks to the master through a NATS JetStream server that runs next to the master.

```mermaid
flowchart LR
    subgraph Master[".NET master"]
        Scheduler
        TaskSource["Task source adapter"]
        ForgeAdapter["Forge adapter"]
        Decision["Decision service"]
        Human["Human channel (web UI)"]
        Registry["Node registry"]
        MasterDb[("SQLite · source of truth")]
    end
    subgraph Worker[".NET worker × N"]
        NodeAgent["Node agent"]
        Workspace["Workspace manager · git worktree"]
        Supervisor["Sidecar supervisor"]
        Sidecar["Agent sidecar · Python + SDK"]
        WorkerDb[("SQLite · outbox, inbox")]
    end
    Nats[["NATS JetStream"]]
    Scheduler -- "connects" --> Nats
    NodeAgent -- "connects, TLS" --> Nats
    TaskSource -- "poll issues, write back" --> Forge
    ForgeAdapter -- "pull requests" --> Forge["Git forge · Forgejo, GitHub, GitLab"]
    Workspace -- "fetch, push" --> Forge
    Human -- "web UI" --> Person["Human"]
    Sidecar -- "shared rate limit" --> ClaudeApi["Claude API · organization key"]
```

Arrows to NATS point the way the connection is opened: both the master and the workers dial out to the NATS server, so only that server needs an open port.

| Component | Runs on | Responsibility |
| --- | --- | --- |
| Scheduler | Master | Picks ready tasks by priority (later also by conflict risk), matches them to free workers, assigns them persistently; re-planning is a human's decision |
| Task source adapter | Master | Polls the tracker (Forgejo issues in the MVP), maps issues to internal tasks, writes status and results back |
| Forge adapter | Master | Keeps the repository catalog, opens pull requests and follows their review state |
| Decision service | Master | Stores questions and answers, finds similar past decisions, routes the rest to a human |
| Human channel | Master | Web UI for escalated questions, review of decisions, task and node status |
| Agent channel | Master | MCP server with the same task operations as the web UI, so that an agent can drive and check tasks end to end |
| Node registry | Master | Known workers, their capabilities, heartbeats and online state, protocol version; reconciles a worker's tasks when it reconnects |
| NATS server | Master host | Durable streams for commands and events, delivery acks, redelivery, deduplication |
| Node agent | Worker | Holds the NATS connection, accepts tasks, reports progress, keeps the local outbox and inbox |
| Workspace manager | Worker | A cached clone per repository; a task's working copy as a set of worktrees, one branch per task in each; push of the changed branches; cleanup after the task ends |
| Sidecar supervisor | Worker | Starts, watches and restarts sidecar processes; one sidecar per running session |
| Agent sidecar | Worker | Python process with the Claude Agent SDK; runs a session, exposes the `ask_person` tool (the permission callback later) |

**Transport.** NATS JetStream, through the official .NET client (NATS.Net). Workers connect over TLS, each with its own NKey and permissions limited to its own subjects. JetStream provides persistence while a peer is offline, acknowledgements, redelivery and publish-side deduplication, so the project does not implement its own reliable delivery. An SSH tunnel is no longer required; it stays an option where the NATS port cannot be exposed. Details are under Messaging.

**Sidecar link.** The node agent talks to its sidecar over stdio, one JSON object per line. The sidecar holds no state of its own: the session id and every event go to the node agent, which stores them before acknowledging.

**Storage.** SQLite in WAL mode on every node (the earlier LiteDB idea is dropped: it has no vector search and weak multi-process support). The master's database is the source of truth for tasks, sessions and decisions; a worker's database holds only its outbox, inbox and the state of its running sessions.

**Credentials.** Workers use an organization API key. Rate limits are shared across all workers, so the scheduler caps concurrent sessions.

## Abstractions

Five seams keep the MVP's choices replaceable; each has one implementation in the MVP.

| Interface | MVP implementation | Later |
| --- | --- | --- |
| `ITaskSource` | Forgejo issues, polling | YouTrack, GitHub and GitLab issues, webhooks |
| `IHumanChannel` | Built-in web UI | Telegram, Slack |
| `IAgentRuntime` | Python sidecar with the Claude Agent SDK | TypeScript sidecar, Managed Agents |
| `IDecisionStore` | SQLite with full-text search | Embeddings with `sqlite-vec` |
| `IForge` | Forgejo | GitHub, GitLab, other Git hosts |

**ITaskSource** — `FetchAssigned()`, `Comment(issue, text)`, `CloseIssue(issue)`. The source is where work is handed over, not the source of truth: a task's state lives in the master's database only, is shown in the web UI, and reaches the issue as comments.

**Definition of Ready.** An issue is ready when a person assigns it to the forge user the master acts as, the way work is handed to a colleague; the master learns that user from its token. An assigned issue becomes a task once: the assignment stays on the issue throughout, so it is not a signal that can be given twice, and a failed or cancelled task is started again from the master (web UI or API), not from the issue, optionally with a note that the new session gets with the task. The master comments on the issue when it takes it, when its pull requests wait for review, when a review is worked in, and when the task fails or is cancelled, and closes it once the task is done. Closing the issue or taking it off that user cancels a task that has not ended, its running session stopped first; its open pull requests stay for a person to close or merge, and the task stays in the web UI with its history. Labels carry no state; the only ones the master reads are `repo:*`, which pick a workspace task's members. In YouTrack readiness may instead map to a configured status value (e.g. *Ready for agent*) or a custom field, chosen per project.

**IHumanChannel** — `Ask(question)` returns a ticket id; answers come back as events. It also delivers notifications (task done, task failed, decision to review).

**IForge** — `FindOrCreatePullRequest(repository, branch, baseBranch, title, body)`, `GetPullRequestState(repository, number)` (open, merged or closed, with review comments), `DescribeRemote(repository)` (clone URL and how to authenticate). Only the hosts' APIs differ: fetching, branching, worktrees and pushing are plain git and the same for every host, so they live in the worker's workspace manager, not in the adapter.

**Repository catalog.** The master keeps the repositories it knows: name, forge, remote URL, default base branch. The forge is chosen per repository, so one task may end in pull requests on different hosts. A worker declares which repositories it serves and holds only the git credentials to push to them, while the forge API tokens stay on the master.

**Workspaces.** Some repositories are worked on together: a root repository on its own forge holds the shared scaffolding (agent instructions, scripts, cross-repository docs) and the member repositories are cloned into fixed folders inside it, which the root's `.gitignore` excludes. A workspace in the catalog names its root repository, its members with their paths, the members a task gets when its issue names none, and which members a member's tests depend on. The root is a repository like any other, on a forge, since tasks change it too (shared docs, plans, scripts) and any worker must be able to clone it. Each repository, root or member, keeps its own base branch from its catalog entry. A repository is an entry of its own and may belong to several workspaces.

- **A task targets a workspace and a set of its members.** The root is always checked out, since it carries the shared rules; of the members only those the task needs. The set must include everything the task's tests need to run, so a workspace can declare which members a member's tests depend on, and the master adds them. A task may override the base branch of a member (e.g. a pair of feature branches across two repositories).
- **Where tasks come from.** An issue in the root repository is a cross-repository task, its members chosen by labels such as `repo:backend`, or the workspace's default members if it has none; members that must not be touched without a reason (deployment, a site shared with other workspaces) are simply left out of the defaults. An issue in a member repository is a task on that member alone, run inside the workspace the repository's catalog entry names as its home, so the agent sees the shared rules; a repository with no home workspace, or outside any workspace, is worked on alone. A base branch other than the default is set per member only for tasks entered through the API.
- **The agent is told what is there.** The prompt lists the members present and those left out, so the agent does not try to build or start a missing one.
- **Done means every pull request is merged.** A task's result lists, per repository, its branch, commit and pull request; each pull request's description links the issue and its sibling pull requests. The task is *Done* when all of them are merged, and the master then closes the issue itself, since a pull request in a member cannot close an issue in the root. A review asking for changes on any of them goes back to the same session, with the reviews grouped by repository. A pull request closed without merging cancels the task, and the master comments on the issue which of the others were already merged, for a human to sort out.

**Who does what with git.** The worker keeps one bare clone per repository as a cache, shared by every workspace and task, and fetches before each task. The task's working copy is a set of worktrees from those caches: the root's at `<tasks>/<task-id>`, each member's in its folder inside it, each on the task's branch in that repository from its base branch. Tasks in different workspaces that touch the same repository therefore get separate worktrees, not separate clones; base branches are never checked out themselves, so git's one-branch-one-worktree rule does not get in the way. After every run the worker pushes the branches that moved from their base; it keeps every worktree until the task ends, since a review may need changes in a repository the first run left alone. A task ends for the worker when the master releases it: once its pull requests are merged or one is closed, and as soon as a run leaves it failed or cancelled, so that a task started again gets a fresh working copy. The worker keeps a member's folder out of its root's view through the root's `info/exclude`, so a root that does not ignore it stays clean. The master opens a pull request per pushed branch through `IForge`. Because the branches are on the remotes, a working copy can be rebuilt on any worker.

**Task branch names.** Teams name branches by their own conventions, so the master names each task branch when the task is created and keeps the name for every run: a name given with the task through the API, else one made from a template, per repository in the catalog or one for the master, such as `agent/{issue}-{slug}` (placeholders: the issue number, a slug of the title, the task id, its first eight characters, the repository). The name is settled once and stored, never worked out again on a worker, so a retry, a review or a re-planned task finds the branch and the pull request it had. A template does not always give a good name: a task entered through the API has no issue, a title mostly not in Latin letters makes a slug that says little, and a name may be too long, refused by git or already another task's branch in that repository (case ignored, since a branch is a file in a clone on Windows). The master then leaves the branch unnamed and records why, which the task page shows, and the name becomes a decision for a person, prepared by the agent: before any other work, it looks at how the repository names its branches (its instructions, `git branch -r`) and proposes up to five names through a tool of its own, `propose_branch_name`, told why the template gave none. The proposals reach the person as a question like any other the agent asks, and the task waits; the person picks one or writes their own, which the master checks as it checks a given name and keeps. Until then the worker works on `agent/<task-id>` and pushes nothing; with the name it renames that branch, which was never pushed, or, if the remote already has a branch of that name and nothing was done yet, carries that branch on. A session that proposes no name, even after one more turn asking for it, fails the task.

**Commits are the agent's.** The agent commits by the rules of each repository (its own conventions and commit hooks, read from the repository's agent instructions). If a successful session leaves uncommitted changes, the worker resumes it once with a message naming the dirty folders of the working copy (`./` for the root, a member's path for a member), asking for the commits and telling the agent to stay inside the working copy; if changes remain after that, the task fails with that reason. The worker never commits on the agent's behalf, so no commit in a foreign style reaches the history. Each session runs on Claude Code's own system prompt with AgentSwarm's rules appended: nobody watches the session but a choice that is not the agent's goes to a person (see *Questions*), the agent stays inside its working copy, and it commits but never pushes or opens pull requests. It cannot reach the remote either, so it does not fetch: the worker fetched every repository just before the run, and the agent rebases onto those `origin/*` branches. It reads the repository's own instructions (CLAUDE.md, project settings) and none of the settings of the account the worker runs as. It does choose the author: the forge user the master acts as, which the master sends with each repository of a task, with the worker's id added to the name (`AgentSwarm bot [worker-1]`); the email stays the account's, so the forge links the commits to it.

**IAgentRuntime** — `Start(task, workspace)`, `Resume(sessionId, message)`, `Cancel(sessionId)`, a stream of events (progress, question, permission request, the tokens of each model response, result).

## Task and session lifecycle

A worker runs one task at a time, and a task holds it only while it is running: a task waiting for a human leaves the worker free, and its session is resumed later from the saved session id.

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Assigned: assigned to a worker
    Assigned --> Running: session starts
    Running --> InReview: PR opened
    Running --> AwaitingAnswer: agent asks a person
    AwaitingAnswer --> Assigned: answers sent, same session
    AwaitingAnswer --> Queued: answered after its worker left, or back to the queue
    AwaitingAnswer --> Cancelled: cancelled
    Running --> Queued: re-planned by hand, or unknown to its worker on reconnect
    InReview --> Queued: PR rejected with a comment
    InReview --> Done: merged
    Queued --> Stopped: stopped by hand
    Assigned --> Stopped: stopped by hand
    Running --> Stopped: stopped by hand
    Stopped --> Running: continued, same session
    Stopped --> Queued: back to the queue
    Stopped --> Cancelled: cancelled
    Queued --> Failed: out of attempts
    Failed --> Queued: started again by hand
    Done --> [*]
    Failed --> [*]
    note right of AwaitingAnswer: worker left free, session id saved
```

Any state before *Done* can also move to *Cancelled* from the web UI; it is left out of the drawing.

**Stopped.** A person can stop a queued, assigned or running task (a **Stop** button on its page, `POST /tasks/{id}/stop`), like the stop button of Claude's own UI; a session that runs away no longer needs the worker service stopped, which stops every task on it. The master sends `CancelTask`, the worker cancels the run (the sidecar is asked to cancel and killed after the grace period) and **pushes nothing**: commits made in this run stay in the worker's working copy. The task is *Stopped*: its working copy and session wait on the same worker with no time limit, as for a task in review, and it leaves the worker free for other tasks. The issue is told by a comment. A task that was only queued has no working copy and is stopped on the master alone. The worker answers `CancelTask` with a cancelled result, which tells the master the run really ended; until then the page shows the task as stopping and offers nothing, so that no later command overtakes the cancellation. A stopped task has three ways out, each a button on its page and an API route:

- **Continue** (`POST /tasks/{id}/continue`): the same session on the same worker carries on with the working copy as it was left (`ContinueTask` with a message saying it was stopped and should go on). A task stopped before its session started is simply queued again.
- **Back to the queue** (`POST /tasks/{id}/requeue`): the worker drops the working copy and the session, unpushed commits included (`ReleaseTask`), and the task is planned anew on any worker. What earlier runs pushed stays: the new session starts from the task branch on the forge, and an open pull request stays open, as when a removed worker's task is re-planned.
- **Cancel** (`POST /tasks/{id}/cancel`): the worker drops the working copy and the task stays *Cancelled* until a person starts it again (retry), deletes it, or its issue is closed.

**Delete.** A done, failed or cancelled task can be deleted for good (a **Delete** button on its page, `DELETE /tasks/{id}`): its events, decisions, changes and repositories go with it, and the worker is told to drop any working copy left. The tokens and cost it ran up stay in the usage statistics. The issue is not touched: while it is open and assigned to the master's user, the task is imported again, so close or reassign the issue to be rid of it.

**Assignment is persistent.** A task stays assigned to its worker until it ends or a human takes it away; nothing expires on its own. A worker that drops off the network for a while picks its tasks up where it left them, instead of the swarm starting them again elsewhere.

- **Heartbeats are for watching, not for leases.** Every 15 s a worker reports that it is alive; the web UI shows it online or offline. A worker offline longer than a threshold (10 minutes to start with) raises a notification listing its tasks, and a human decides whether to wait or to re-plan them, one by one or all at once.
- **Assignment number (fencing).** Every assignment of a task carries a number that grows with each re-planning. `AssignTask` sends it, and the worker puts it on every event of the task; the master ignores events with an older number. So a worker that comes back after its task was re-planned cannot report progress or a result for it.
- **Reconciliation on reconnect.** On registration a worker lists its unfinished tasks with their assignment numbers, and the master compares that list with its own records:

  | Case | Action |
  | --- | --- |
  | Both agree | Work goes on |
  | The master holds a task assigned to this worker that the worker does not know (e.g. it lost its database) | The task returns to *Queued*; the human is notified of the mismatch |
  | The worker runs a task the master re-planned, cancelled or assigned with another number | The master sends `CancelTask`; the worker stops the session and drops the workspace; the human is notified |

- **Re-planning keeps the work.** The new worker starts from the pushed task branches, under the names the master settled, where they exist, from the base branches otherwise. The old worker, if its cancel has not reached it yet, cannot overwrite that work: it pushes a rewritten task branch only with a lease on where it last saw that branch, so its push is refused.
- **Attempts.** An attempt is counted when a session fails, not when a worker goes missing; after the maximum (3 to start with) the task goes to *Failed* for a human to look at.

**Awaiting an answer.** When the agent asks a person, its turn ends and the worker reports the questions with the session id, pushing nothing. The task moves to *AwaitingAnswer* and leaves its worker free; it waits with no time limit, as a stopped task does. The answers go to the same worker as `ContinueTask` and resume the session; if that worker has left the swarm, the task is queued for a new session with the answers in its prompt. A person may instead send the task back to the queue or cancel it.

**Resume affinity.** The Agent SDK keeps a session's transcript in files on the machine that ran it, and the workspace is there too. A resumed task therefore goes back to the same worker, and its worktree is kept until the task ends, since the transcript is filed under the working directory. If a human removes that worker from the swarm, its tasks are re-planned to another worker and start a new session from the pushed branches, with the task's earlier runs and the review comments in the prompt. The task branches are pushed after every run from stage 2 on, so only the transcript ties a session to its worker; shipping the transcript is deferred.

**Safe re-runs.** A task may run more than once after a crash, so every outward effect is idempotent: one branch per task and repository, named once by the master, a pull request is created only if none exists for that branch, a status write to the tracker carries the state it moves from.

**Done means reviewed.** The agent's result is a pull request; the task is *InReview* until a human decides on it:

- **Merged:** the task is *Done*; the pull request names the issue (`Closes #N`), so the issue closes with it.
- **Changes requested** (a review asking for changes, with comments): the task is re-queued to its worker and the same session resumes with the review comments as the next message.
- **Closed without merging:** the task is *Cancelled* and is not retried.

The pull requests are followed in every state of the task, not only in review: one merged or closed while a review is worked in, or while the task is stopped, ends the task the same way, its running session stopped first.

**Master review before the pull request (after the MVP).** Later the master reviews the pushed branch before opening the pull request and, when it finds significant problems, sends the task back to the worker with the findings as the next message; minor remarks go into the pull request description instead. Until then the pull request is opened as soon as the branch is pushed.

**Choosing what runs next.** In the MVP the scheduler takes ready tasks by priority, oldest first, and conflicts between tasks show up as conflicting pull requests for a human to sort out. Later the master plans against conflicts: it looks over the backlog and picks the next tasks by priority and by the risk that they touch the same code as the tasks already running. A task that makes a breaking change hurts parallelism, so it waits until last; if its priority is high, it runs on its own, with nothing else in its repositories, or alongside tasks unlikely to clash with it.

## Messaging

NATS JetStream carries the messages and handles acknowledgement and redelivery; the project keeps only what a broker cannot do for it: a local outbox, because the state change and the publish are two separate writes, and idempotent handlers, because redelivery can always happen.

**Streams and subjects.**

| Stream | Subjects | Direction | Retention | Consumer |
| --- | --- | --- | --- | --- |
| `COMMANDS` | `swarm.worker.<workerId>.cmd` | Master → Worker | Work queue: removed once acknowledged | One durable consumer per worker, filtered on its own subject |
| `EVENTS` | `swarm.evt.<workerId>.<taskId>` | Worker → Master | Limits: kept 7 days | One durable consumer on the master |

Every subject a worker writes to starts with its own id, so its NKey permissions can be written as prefixes: publish to `swarm.evt.<workerId>.>` and `swarm.worker.<workerId>.hb`, consume only from `swarm.worker.<workerId>.cmd`. A subject keyed by the task alone would let any worker publish events for any task.

Registration and heartbeats need no persistence and use core NATS: `Register` is a request on `swarm.master.register` that the master answers, and heartbeats are plain publishes on `swarm.worker.<workerId>.hb`. Assignments and their numbers stay in the master's database, because the master is their only writer.

**Envelope.** Every message carries `message_id` (UUID), `sender`, `correlation_id` (task or session), `seq` (per correlation, increasing), `type`, `protocol_version`, `created_at` and a payload. `message_id` is also sent as the `Nats-Msg-Id` header, which turns on JetStream's deduplication.

**Outbox.** A state change and the message announcing it are written in one SQLite transaction. A relay publishes unsent rows to JetStream and marks a row sent when the server's publish acknowledgement arrives. After a restart it republishes everything not yet acknowledged; the same `Nats-Msg-Id` makes the server drop the copy if it falls within the duplicate window (10 minutes).

**Inbox.** The receiver stores `message_id` in the same transaction as the effect of the message and acknowledges to JetStream only after that commit. A duplicate (a redelivery after a lost ack, or a republish outside the duplicate window) is acknowledged and skipped. Messages for one correlation are applied in `seq` order; a gap holds later messages until the missing one arrives, so ordering does not depend on consumer settings.

**Delivery settings.** Explicit acks; an ack wait of 30 s, with *in progress* acks from handlers that run longer; at most 5 deliveries. A message that exhausts them raises a JetStream advisory, which the master logs and shows in the web UI as a failed delivery.

**Message types in the MVP**

| Direction | Type | Carried on | Purpose |
| --- | --- | --- | --- |
| Worker → Master | `Register` | Core request/reply | Capabilities, version, unfinished tasks with their assignment numbers; the reply accepts or refuses |
| Worker → Master | `Heartbeat` | Core publish | Liveness, shown as the worker's online state |
| Master → Worker | `AssignTask` | `COMMANDS` | Task, assignment number, resume flag and session id |
| Master → Worker | `CancelTask` | `COMMANDS` | Stop a session and release the workspace |
| Master → Worker | `ContinueTask` | `COMMANDS` | The next message of a finished session: a review's comments, or a person's answers to the agent's questions |
| Worker → Master | `TaskProgress` | `EVENTS` | Status, short summary |
| Worker → Master | `TaskUsage` | `EVENTS` | Tokens of one model response by kind (input, cache write, cache read, output) and its model, sent as the response comes; the master prices it from its own price table |
| Worker → Master | `TaskResult` | `EVENTS` | Outcome, branch, PR link, turns; with *awaiting answers*, the agent's questions |

**Versioning.** `Register` carries the protocol version; the master refuses a worker outside the supported range, so workers and master can be upgraded separately.

**Alternative considered: Temporal.** A durable-execution engine would also replace the scheduler, retries and the wait for a human (workflow per task, signals, a task queue per worker for resume affinity). Its activity heartbeats and timeouts would have replaced leases, but assignment is now persistent and re-planned by hand, so that part of its value is gone. It moves the source of truth for task state out of SQLite and adds a server with its own database, so it is evaluated in a short spike before stage 6 rather than adopted now.

## Questions, decision memory and escalation

Every question is answered by a human in the MVP; the master only shows similar past decisions next to it, and answers on its own later, once the suggestions prove accurate.

**How an agent asks.** The sidecar gives the agent an in-process MCP tool, `ask_person`, in place of Claude Code's own `AskUserQuestion`, which has no one to answer it in an unattended session. One call asks up to four questions, each with two to five options, the one the agent recommends (any number, for a question that takes several options) and why the choice matters. The tool tells the agent to end its turn, and the questions ride on the session's result; the session is suspended (see the lifecycle above). The agent's rules ask it to leave to a person only a choice that changes the outcome and that neither the task, the code nor the repository's conventions settle, and to decide minor ones itself, saying so in its final message.

- **Answers.** The task's page shows the open questions with the recommended options chosen; a person may choose others and add a note, and sends all the answers at once. Each round of questions and its answers stay on the page as the task's decisions, and the issue is told each round by a comment that points to the page.
- **Not yet:** non-blocking questions (the agent goes on with a stated assumption that is recorded for review), permission requests from the SDK's permission callback, answers on the issue, and decision records with precedent search (stage 7).

**What a decision record holds.** Question as asked, the agent's context (task id, project, repository, component, relevant files), the answer, the rationale, who decided (person or precedent), when, the scope it applies to, and an optional expiry or a *revoked* flag.

**Finding precedent.**

1. Narrow candidates by scope: same project, then same repository and component.
2. Rank them with full-text search (SQLite FTS5); embeddings come later.
3. An LLM judge reads the question and the top candidates and says whether one applies, with a confidence and a reason.

**Escalation.** In the MVP every question goes to the human channel, with the judge's suggestion pre-filled; the person accepts, edits or rejects it. Each accept and reject is logged, which gives the accuracy figure that decides when to switch auto-answering on.

**Auto-answering (after the MVP).** Above a confidence threshold, and only for kinds other than *permission*, the master answers by itself and lists the answer in a review queue. Overriding it revokes the precedent and sends the correction to the session.

**Guarding the resolver.** The question text comes from an agent that has read the repository and the issue, so it may carry injected instructions. The judge only chooses among stored answers and never writes a new one; permission requests are never answered from precedent.

## Isolation, security and budgets

Agents run shell commands, so each session is confined to its own workspace and its own limits, and the master can stop any of them.

- **Workspace.** One git worktree per task under a dedicated OS user on the worker; containers per task come later. Until then the tasks of one worker share that user, so nothing but the prompt keeps an agent out of other tasks' working copies and the repository caches; an account or a container per task is a stage-6 topic.
- **Permissions.** The SDK runs with an explicit allow-list of tools and commands; anything outside it becomes a *permission* question to the human.
- **Secrets.** Workers get only what tasks need: the API key, a git token limited to the target repositories with no rights to merge into the main branch. Tracker and forge API tokens stay on the master. A known trade-off for now: the agent runs as the worker's own account, so it can read the worker's settings and with them the Claude API key or subscription token. Only a proxy that adds the credential on the way out would keep it from the agent; whether a subscription can be used through one is not settled.
- **Budgets.** Per task: a token and cost ceiling, a wall-clock limit and a turn limit; reaching one stops the session and asks the human whether to extend.
- **Concurrency.** Each worker runs one session at a time, the unit a container per task will isolate; more parallelism means more workers. A global cap on running sessions protects the organization's rate limits.
- **Stop controls.** Cancel one task, drain one worker, or pause the whole swarm from the web UI.
- **Audit.** The master keeps every session's events, questions, answers and costs.

## MVP stages

The MVP is built in seven stages, each ending in something that runs end to end; the risky parts (the sidecar and suspend/resume) come first, the distributed parts later.

1. **One agent, end to end, on one machine.**
    - Master and one worker in separate processes, a local NATS server with JetStream, no TLS yet.
    - Sidecar runs one Agent SDK session in a git worktree; events stored in SQLite.
    - Tasks are entered by hand through a minimal API.
    - *Exit:* a hand-written task produces a branch with commits, and its events and cost are visible.
    - *Status:* implemented; see the README for how to run it. Not yet covered: a failed task is not retried.
2. **Forgejo and the web UI.**
    - `ITaskSource` for Forgejo issues: polling, Definition of Ready by assignment to the master's forge user, comment write-back.
    - Repository catalog in the master's configuration, the forge chosen per repository; the worker keeps a cached clone per repository, filled from the catalog's URL, fetches before a task and pushes the task branch after it.
    - Credentials: the master acts on Forgejo as a dedicated bot user with an API token; each worker pushes over SSH with a deploy key with write access, one per worker and repository.
    - The task's state lives in the master's database and the web UI only, the issue is told of it by comments; issues polled every minute, pull requests every 2 minutes. The prompt is the issue's title and text with a link to it. A `model:<name>` label picks the model the task runs on, a master setting the model of the others, so that trial runs can use a cheap one.
    - Ready for workspaces without building them: a task targets a workspace (here always a single repository), and its result is a list of per-repository changes, so the protocol and the schema need no change in stage 3.
    - The agent commits; the worker's fallback commit from stage 1 is replaced by one follow-up turn asking for the missing commits. With no one to approve a request, the session may run any command in Bash or PowerShell, which committing, building and testing need; the account it runs as is what bounds it.
    - `IForge` for Forgejo: pull request per task, created only if none exists for the branch; review outcomes as under *Done means reviewed*: changes requested resume the same session on the same worker, which keeps the task's worktree until the task ends; removing a worker from the swarm re-plans its tasks to a new session elsewhere.
    - Task source and forge tests run against a real Forgejo (latest release, pinned tag) in a container; the master's logic is tested with in-memory fakes.
    - Web UI in the master: Blazor with interactive server rendering on Fluent UI Blazor, updated live over its SignalR connection: tasks, sessions, their events by run (consecutive tool calls as one line naming the tools; the master's own steps, such as a review sent back or a retry with its note, among them, each run with its tokens and cost) and costs, token usage over time by hour or day, workers and the task each one runs; a task's page stops, continues, requeues or cancels it, starts a failed or cancelled task again, with an optional note for the agent, and takes the answers to the agent's questions, keeping each round with what was decided. No authentication; the master listens on localhost only.
    - *Exit:* a Forgejo issue assigned to the bot becomes a pull request and the issue is told it waits for review with no manual step, and a review asking for changes is worked into the same pull request by the same session; checked end to end against a Forgejo container.
    - *Status:* implemented; see the README for the Forgejo, bot and deploy-key setup. The web UI lives under `/ui` and refreshes each open page from the database once a second over its SignalR connection rather than pushing events. A running task can be stopped from its page and then continued, queued again or cancelled (see *Stopped* above). Not yet covered: a removed worker's working copies are left on its disk.
3. **Workspaces.**
    - Workspaces in the catalog: root repository (on the forge), members and their paths, default members, test dependencies between members; a home workspace per repository for its own issues.
    - Working copy built from worktrees: the root plus the members the task needs, with the members their tests depend on; the prompt lists what is present and what is not.
    - Tasks from root-repository issues with members chosen by labels; tasks from member-repository issues run inside their workspace.
    - Push and a pull request for every changed repository, linked to the issue and to each other; the task is *Done* when all are merged, and the master closes the issue. All repositories are on Forgejo in this stage; the model already allows a forge per repository, but a workspace whose repositories live on GitLab or GitHub waits for the integrations stage.
    - The environment is prepared by the agent, following the workspace's own agent instructions; the worker runs no setup command yet.
    - *Status:* implemented; see the README for the catalog's workspaces and the `repo:*` labels. Not yet covered: a task that no worker can take, because none serves all of its repositories, waits without a word in the web UI or on its issue.
    - *Exit:* an issue in a workspace's root repository yields linked pull requests in the root and in two members, and the task closes once all are merged; checked end to end against a Forgejo container.
4. **Node installation.**
    - One script per kind of node, run as administrator, installs what the node needs and the node itself; run again, it upgrades the node, and with `-Uninstall` it removes it, keeping the data unless told otherwise. It installs from a `dotnet publish` output in a local folder for now, from published releases later.
    - Master: NATS as a native Windows service (Docker was only ever used for NATS), the master as a Windows service under a virtual account, its configuration (catalog, forges, the bot's token) in a file under `ProgramData` that only the service and administrators can read, and a check of `/health` at the end.
    - Worker: git with Git Bash (which Claude Code needs on Windows), PowerShell 7, and uv to give the sidecar a Python and an environment of its own in the program folder; the worker as a Windows service under a virtual account without administrator rights, since the agent runs commands as that account, and one that needs no password to keep; the Claude API key or a subscription's long-lived token (`claude setup-token`) given to the installer and kept in the worker's settings file, which only the service and administrators can read, rather than in the service's environment, which every user can read; a worker tells the master on registration how its agent signs in, and one with no way to is given no tasks; one SSH key for the machine, registered on the forge as the key of a machine user, since not every forge lets one deploy key serve several repositories; a key per repository stays possible.
    - Repository hooks: a repository shapes what a worker does with it through scripts in `.agentswarm/hooks/`, named after the event, with the extension of the worker's platform (`.ps1` on Windows). The first is `provision-worker`, which installs what working on the repository needs (SDKs, package managers) and may be run any number of times. The worker runs it without elevation, one hook at a time, when it first takes a task of the repository and again whenever the hook changes, taken from the base branch, never from a task branch the agent can change; in a workspace, the hooks of the root and of every member present run. A failure, or a run past the timeout, fails the task before its session starts, naming the hook and the repository, with the end of its output; the full output is logged on the worker.
    - Master and workers share one machine for now: NATS listens on localhost only until TLS and NKeys come with several workers.
    - Windows only, checked on a developer machine rather than a clean one.
    - *Exit:* on one Windows machine the two installers bring up NATS, the master and a worker as services; a task on a repository with a `provision-worker` hook runs the hook once, then the session; installing again upgrades without losing data.
    - *Status:* implemented; see the README for both installers and for writing hooks. Checked on a developer machine: the worker registers with the master, runs a repository's hook under its service account and starts the agent; a session with a real API key and a push over SSH to a forge are not yet checked under the service. A hook cannot use winget, which does not work in a service; it installs through tools that do (`dotnet-install.ps1`, `uv`, `npm`) or from downloads.
5. **Questions and suspend/resume.**
    - Before the stage starts: settle the role of `Answer` (open question below).
    - `ask_person` tool and permission requests routed to the master.
    - *AwaitingAnswer* frees the worker; the answer resumes the session on the same worker.
    - Questions answered in the web UI; every answer stored as a decision record.
    - *Exit:* an agent asks, its worker is freed, a human answers hours later, and the session finishes the task.
    - *Status:* begun. The agent asks through `ask_person` and the answers continue its session through `ContinueTask`, so no `Answer` message is needed; questions and answers are kept per task, by round, and shown on the task's page. Not yet covered: permission requests, non-blocking questions and decision records.
6. **Several workers, reliably.**
    - Spike on Temporal first; continue with NATS unless it clearly wins.
    - TLS and per-worker NKeys for NATS; heartbeats and online state; persistent assignment with assignment numbers; reconciliation on reconnect; offline and mismatch notifications; re-planning by hand in the web UI; retries of failed sessions.
    - Outbox and inbox on both sides, redelivery limits and failed-delivery alerts; budgets, cancel, drain, pause.
    - *Exit:* killing a worker, the master or the NATS server mid-task loses no task and never runs one task on two workers at once: a short outage resumes the work where it stopped, a re-planned task's old worker is stopped on reconnect (checked by a fault-injection test).
    - *Status:* begun. Heartbeats every 15 s on core NATS; the master keeps the last one in its database, so a restart of the master does not show every worker offline, and shows a worker online until three are missed. New tasks go to online workers only; a worker offline for 10 minutes that holds tasks is listed on the dashboard, rather than in a notification, until a person waits it out or takes it out of the swarm. Not yet covered: the rest of the stage.
7. **Precedent suggestions.**
    - Scope filter, FTS5 search and the LLM judge; the suggestion is pre-filled in the web UI.
    - Accept and reject rates logged per project.
    - *Exit:* repeated questions show a suggestion, and the accept rate is measured on real use.

## After the MVP and open questions

**Deferred**

- Automatic answers from precedent, with a review queue and revocation.
- Embeddings for search (`sqlite-vec`, an embedding provider still to choose).
- Telegram and Slack channels; grouping of similar open questions.
- Moving a suspended session to another worker.
- Master review of the pushed branch before the pull request, sending the task back on significant findings.
- Integrations stage, when needed: `IForge` for GitLab and GitHub (tested against HTTP fakes and checked by hand, their servers being too heavy or impossible to run in tests); `ITaskSource` for YouTrack, with Definition of Ready by status or custom field, claim, status and comment write-back; then workspaces spanning several forges.
- Master review of a workspace task's changes as one set; merge order of linked pull requests; checking the set together in CI.
- Containers per task; task dependencies.
- Linux nodes: installers and `.sh` hooks.
- More repository hooks, such as `post-checkout` to prepare every working copy (restore, install) and `pre-push`.
- A base branch per member set from the issue, not only through the API.
- Conflict-aware planning: choosing the next tasks by conflict risk, holding back breaking changes (see *Choosing what runs next*).
- Managed Agents as a second `IAgentRuntime`.
- A NATS cluster instead of a single server, for availability of the transport.

**Open questions**

- [ ] Sidecar in Python or TypeScript? Both SDKs are equivalent; Python is assumed here.
- [ ] One sidecar process per session, or one per worker running several sessions?
- [ ] Where does the master run, and who may open the web UI (authentication)? Until stage 6 the master listens on localhost only, without authentication.
- [ ] Which YouTrack statuses and fields map to *Ready*, *In progress by agent*, *In review*, *Done*? To be settled when the YouTrack source is built.
- [ ] Budget defaults per task: tokens, cost, wall-clock time.
- [ ] Secrets a task's environment needs (e.g. a workspace's own `fetch-secrets` step): none for tasks; fetched into the working copy by its setup, accepting that the agent can read them until tasks are isolated; or placed once on the worker machine, outside the working copies?
- [ ] Is a separate `Answer` command needed? The answers to the agent's questions continue its session through `ContinueTask`, so `Answer` may only matter for permission requests answered while the session is still alive. To be settled with permission requests.
- [ ] Temporal or NATS JetStream as the backbone from stage 6 on? Decided by the spike.
- [ ] How does the master estimate a task's conflict risk and whether it is a breaking change: from the issue text by a model, from labels, from the files the previous tasks touched? To be settled before conflict-aware planning.
- [ ] With Temporal, which channel carries the agent's progress stream? Workflow history is limited (about 2 MB per payload, about 50k events or 50 MB per workflow) and an activity heartbeat keeps only its last value, so `TaskProgress` needs a second channel. If that channel is NATS anyway, much of Temporal's advantage is gone; the spike answers this first.
