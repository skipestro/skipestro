# AgentSwarm — Concept & MVP Plan

_As of 2026-12-04._

## Goals and non-goals

AgentSwarm runs coding tasks from a tracker on several Claude Agent SDK workers at once, answers their questions from past decisions, and escalates the rest to a human.

**Goals**

- Pull ready tasks from a pluggable task source (YouTrack first) and run each on a worker node.
- One master node owns planning, state and the decision history; workers only execute.
- A worker's question goes to the master: it is answered from a matching past decision or escalated to a human.
- No lost or duplicated work after a crash of a worker, the master or the link between them.
- Every automatic decision is visible to a human and can be overridden.

**Non-goals for the MVP**

- Answering questions automatically from precedent: the MVP records decisions and only suggests matches; a human confirms each answer.
- Telegram, Slack or other human channels: the MVP has a web UI behind an abstraction.
- Task sources other than YouTrack.
- High availability of the master, multi-tenant use, autoscaling of workers.

## Architecture

One master and N workers, all in .NET; each worker drives Claude Agent SDK sessions through a Python sidecar, and talks to the master over gRPC inside an SSH tunnel that the worker opens.

```mermaid
flowchart LR
    subgraph Master[".NET master"]
        Scheduler
        TaskSource["Task source adapter"]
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
    NodeAgent -- "gRPC via SSH tunnel" --> Scheduler
    TaskSource -- "poll, write back" --> YouTrack
    Human -- "web UI" --> Person["Human"]
    Sidecar -- "shared rate limit" --> ClaudeApi["Claude API · organization key"]
```

The arrow between the nodes points the way the connection is opened: from the worker to the master.

| Component | Runs on | Responsibility |
| --- | --- | --- |
| Scheduler | Master | Picks ready tasks, matches them to free workers, grants and expires leases |
| Task source adapter | Master | Polls YouTrack, maps issues to internal tasks, writes status and results back |
| Decision service | Master | Stores questions and answers, finds similar past decisions, routes the rest to a human |
| Human channel | Master | Web UI for escalated questions, review of decisions, task and node status |
| Node registry | Master | Known workers, their capabilities, heartbeats, protocol version |
| Node agent | Worker | Holds the link to the master, accepts tasks, reports progress, keeps the local outbox and inbox |
| Workspace manager | Worker | One git worktree and branch per task; cleanup after the task ends |
| Sidecar supervisor | Worker | Starts, watches and restarts sidecar processes; one sidecar per running session |
| Agent sidecar | Worker | Python process with the Claude Agent SDK; runs a session, exposes the `ask_master` tool and the permission callback |

**Transport.** The worker opens an SSH connection to the master and forwards a local port (`ssh -L`) to the master's gRPC endpoint. All traffic is one bidirectional gRPC stream per worker. SSH gives authentication and encryption; gRPC gives framing, multiplexing and typed messages. Only the master needs an open port.

**Sidecar link.** The node agent talks to its sidecar over stdio, one JSON object per line. The sidecar holds no state of its own: the session id and every event go to the node agent, which stores them before acknowledging.

**Storage.** SQLite in WAL mode on every node (the earlier LiteDB idea is dropped: it has no vector search and weak multi-process support). The master's database is the source of truth for tasks, sessions and decisions; a worker's database holds only its outbox, inbox and the state of its running sessions.

**Credentials.** Workers use an organization API key. Rate limits are shared across all workers, so the scheduler caps concurrent sessions.

## Abstractions

Four seams keep the MVP's choices replaceable; each has one implementation in the MVP.

| Interface | MVP implementation | Later |
| --- | --- | --- |
| `ITaskSource` | YouTrack, polling | Other trackers, webhooks |
| `IHumanChannel` | Built-in web UI | Telegram, Slack |
| `IAgentRuntime` | Python sidecar with the Claude Agent SDK | TypeScript sidecar, Managed Agents |
| `IDecisionStore` | SQLite with full-text search | Embeddings with `sqlite-vec` |

**ITaskSource** — `FetchReady()`, `Claim(taskId)`, `ReportStatus(taskId, status, comment)`, `AttachResult(taskId, prUrl)`. The source is a mirror, not the source of truth: execution state lives in the master's database and is synced outward.

**Definition of Ready.** A task is ready when its status is a configured value (e.g. *Ready for agent*) or a configured custom field is set; which of the two is a per-project setting. On claim the master moves the issue to an *In progress by agent* status, so it is never picked twice.

**IHumanChannel** — `Ask(question)` returns a ticket id; answers come back as events. It also delivers notifications (task done, task failed, decision to review).

**IAgentRuntime** — `Start(task, workspace)`, `Resume(sessionId, message)`, `Cancel(sessionId)`, a stream of events (progress, question, permission request, result, cost).

## Task and session lifecycle

A task holds a worker only while it is running: a task waiting for a human releases its slot, and its session is resumed later from the saved session id.

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Assigned: lease granted
    Assigned --> Running: session starts
    Running --> InReview: PR opened
    Running --> WaitingForAnswer: blocking question
    WaitingForAnswer --> Queued: answer arrives
    Running --> Queued: lease expired
    InReview --> Queued: PR rejected with a comment
    InReview --> Done: merged
    Queued --> Failed: out of attempts
    Done --> [*]
    Failed --> [*]
    note right of WaitingForAnswer: no lease, session id saved
```

Any state before *Done* can also move to *Cancelled* from the web UI; it is left out of the drawing.

**Leases.** Assigning a task grants a lease to one worker (worker id, expiry). The worker renews it with every heartbeat. An expired lease returns the task to *Queued* and counts an attempt; after the maximum attempts the task goes to *Failed* for a human to look at. Starting values: heartbeat 15 s, lease 2 min, 3 attempts.

**Waiting for an answer.** When the agent asks a blocking question, its turn ends, the sidecar reports the session id, and the task moves to *WaitingForAnswer* without a lease. The answer re-queues it with a resume flag.

**Resume affinity.** The Agent SDK keeps a session's transcript in files on the machine that ran it, and the workspace is there too. In the MVP a resumed task therefore goes back to the same worker. Moving a session between workers (pushing the branch, shipping the transcript) is deferred.

**Safe re-runs.** A task may run more than once after a crash, so every outward effect is idempotent: one branch per task (`agent/<task-id>`), a pull request is created only if none exists for that branch, a status write to YouTrack carries the state it moves from.

**Done means reviewed.** The agent's result is a pull request; the task is *InReview* until a human merges or rejects it. A rejection with a comment re-queues the task with that comment as the next message.

## Messaging

Delivery is at-least-once with deduplication on receipt, which makes it effectively once: an outbox on the sending side, an inbox on the receiving side, both in the same SQLite transaction as the state change.

**Envelope.** Every message carries `message_id` (UUID), `sender`, `correlation_id` (task or session), `seq` (per correlation, increasing), `type`, `protocol_version`, `created_at` and a payload.

**Outbox.** A state change and the message announcing it are written in one transaction. A relay sends unsent rows over the gRPC stream and marks them sent only on the receiver's ack. After a reconnect it resends everything unacknowledged.

**Inbox.** The receiver stores `message_id` in the same transaction as the effect of the message; a duplicate is acknowledged and skipped. Messages for one correlation are applied in `seq` order; a gap holds later messages until the missing one arrives.

**Message types in the MVP**

| Direction | Type | Purpose |
| --- | --- | --- |
| Worker → Master | `Register` | Capabilities, version, free slots |
| Worker → Master | `Heartbeat` | Liveness, lease renewal for running tasks |
| Master → Worker | `AssignTask` | Task, lease, resume flag and session id |
| Master → Worker | `CancelTask` | Stop a session and release the workspace |
| Worker → Master | `TaskProgress` | Status, short summary, token and cost counters |
| Worker → Master | `Question` | A question or permission request from the agent, with context |
| Master → Worker | `Answer` | The answer, its source (human or precedent) |
| Worker → Master | `TaskResult` | Outcome, branch, PR link, final cost |
| Both | `Ack` | Receipt of a `message_id` |

**Versioning.** `Register` carries the protocol version; the master refuses a worker outside the supported range, so workers and master can be upgraded separately.

## Questions, decision memory and escalation

Every question is answered by a human in the MVP; the master only shows similar past decisions next to it, and answers on its own later, once the suggestions prove accurate.

**How an agent asks.** The sidecar gives the agent an in-process tool `ask_master(question, kind, options?, assumption?)`. Permission requests from the SDK's permission callback go the same way, as kind *permission*.

- **Blocking** — the agent cannot go on. Its turn ends and the session is suspended (see the lifecycle above).
- **Non-blocking** — the agent goes on with the stated assumption; the master records it for later review.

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

- **Workspace.** One git worktree per task under a dedicated OS user on the worker; containers per task come later.
- **Permissions.** The SDK runs with an explicit allow-list of tools and commands; anything outside it becomes a *permission* question to the human.
- **Secrets.** Workers get only what tasks need: the API key, a git token limited to the target repositories with no rights to merge into the main branch. YouTrack credentials stay on the master.
- **Budgets.** Per task: a token and cost ceiling, a wall-clock limit and a turn limit; reaching one stops the session and asks the human whether to extend.
- **Concurrency.** A global cap on running sessions protects the organization's rate limits; each worker declares its own slot count.
- **Stop controls.** Cancel one task, drain one worker, or pause the whole swarm from the web UI.
- **Audit.** The master keeps every session's events, questions, answers and costs.

## MVP stages

The MVP is built in five stages, each ending in something that runs end to end; the risky parts (the sidecar and suspend/resume) come first, the distributed parts later.

1. **One agent, end to end, on one machine.**
    - Master and one worker in separate processes, gRPC over localhost, no SSH yet.
    - Sidecar runs one Agent SDK session in a git worktree; events stored in SQLite.
    - Tasks are entered by hand through a minimal API.
    - *Exit:* a hand-written task produces a branch with commits, and its events and cost are visible.
2. **YouTrack and the web UI.**
    - `ITaskSource` for YouTrack: polling, Definition of Ready by status or custom field, claim, status and comment write-back.
    - Pull request per task; *InReview* until a human merges or rejects.
    - Web UI: tasks, sessions, their events and costs.
    - *Exit:* a ready issue becomes a pull request and the issue moves to review with no manual step.
3. **Questions and suspend/resume.**
    - `ask_master` tool and permission requests routed to the master.
    - *WaitingForAnswer* releases the slot; the answer resumes the session on the same worker.
    - Questions answered in the web UI; every answer stored as a decision record.
    - *Exit:* an agent asks, its slot is freed, a human answers hours later, and the session finishes the task.
4. **Several workers, reliably.**
    - SSH tunnel, worker registration, heartbeats, leases, retries.
    - Outbox and inbox on both sides; budgets, cancel, drain, pause.
    - *Exit:* killing a worker, the master or the tunnel mid-task loses no task and never runs one task on two workers at once (checked by a fault-injection test).
5. **Precedent suggestions.**
    - Scope filter, FTS5 search and the LLM judge; the suggestion is pre-filled in the web UI.
    - Accept and reject rates logged per project.
    - *Exit:* repeated questions show a suggestion, and the accept rate is measured on real use.

## After the MVP and open questions

**Deferred**

- Automatic answers from precedent, with a review queue and revocation.
- Embeddings for search (`sqlite-vec`, an embedding provider still to choose).
- Telegram and Slack channels; grouping of similar open questions.
- Moving a suspended session to another worker.
- Containers per task; task dependencies and file-conflict checks between tasks.
- Managed Agents as a second `IAgentRuntime`.

**Open questions**

- [ ] Sidecar in Python or TypeScript? Both SDKs are equivalent; Python is assumed here.
- [ ] One sidecar process per session, or one per worker running several sessions?
- [ ] Where does the master run, and who may open the web UI (authentication)?
- [ ] Which YouTrack statuses and fields map to *Ready*, *In progress by agent*, *In review*, *Done*?
- [ ] Budget defaults per task: tokens, cost, wall-clock time.
- [ ] Does a rejected pull request re-queue the task automatically, or wait for a human?
- [ ] Resume affinity: is pinning a resumed session to the same worker acceptable for the MVP?
