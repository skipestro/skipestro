---
title: Tasks on the Master
---

## Creation and the working copy

`POST /tasks` → `Queued`. `TaskTargets` works out the task's working copy from the catalog (a repository alone, or
a workspace: its root and all its members) into `task_repositories`, each with its task
branch ([branch-names.md](branch-names.md)). `CatalogRules` keeps workspaces that point at nothing
out of the catalog.

A task is on a repository or on a workspace, and what it is on settles its working copy: a repository is worked on alone whatever
workspaces it is in, and a workspace always comes whole, so that a session finds the layout its instructions speak of. Another set of
repositories is another workspace. `tasks.repository` of a workspace task is the root; the repository of its issue is
apart from it, in `tasks.issue_repository` ([forge.md](forge.md)).

## Drafts

A `Draft` is a task no worker gets: written by hand (`POST /tasks` with `draft`) or following an issue
([forge.md](forge.md)). `TaskDrafts.QueueAsync` (`POST /tasks/{id}/queue`, MCP `queue_draft`)
turns the same task into a queued one, with the spec given then. The draft of an issue is refused without a title and a
description: its own text follows the issue, so the issue's author could swap it between the reading and the queuing. `task_repositories` is filled only at that moment,
so that a draft reserves no branch name and its branch is named after the final title.

## Scheduling

`Scheduler` (on a timer) picks a registered, online worker that is allowed what the task is on, by its name, runs no
other task and registered the task's agent and the components it needs as ready, sets `Assigned` and enqueues `AssignTask` in one
transaction. `AssignTask` carries the workspace layout appended to the prompt, and per repository its branch and the author of
the agent's commits, whom the catalog names for each forge rather than the forge being asked: not every token belongs to a user.

Being allowed a workspace allows no task on its repositories alone, nor the other way round: which of the two a worker takes is for
the person who sets it up. The worker checks it once more when it runs the task, as its settings may have changed since it registered.

A task without an agent of its own gets `Master:DefaultAgent` when it is first assigned, and keeps it from then on: only
the agent that ran a session can resume it. The scheduler never falls back to another agent; `TaskAttention` says what
the task waits for. The master takes any agent name, since a worker that has it may register later. Its default models
are names the default agent knows, so other agents do not get them.

A worker may be limited to some repositories and workspaces, for trust or to try something out; without either it takes all of the catalog. What a
repository needs of a machine is no reason to limit workers: it would have to be repeated for each of them, and is told by required components.

What a task needs is the union of `Requires` of its workspace, of every repository in its working copy and of its own (`tasks.requires`). The catalog's part is
read in each round and never kept with the task, so a changed catalog holds for tasks that wait already. Components match by name alone:
a version that matters belongs into the name. A task that has started stays with its worker whatever becomes of the components there.

An assignment never expires: a task stays with its worker until it ends or a person takes it away, so a worker that
drops off the network picks its tasks up where it left them. Heartbeats only show a worker online or offline; one
that is gone for good is for a person to remove (`DELETE /workers/{id}`), which re-plans
its tasks. Do not add a lease that re-plans on its own.

## Worker events

`WorkerEventApplier` applies `TaskProgress` / `TaskResult` (ignoring events from a worker that does not own the
task) and moves the task to `Running`, then `InReview` / `Failed` / `Cancelled`. A `TaskUsage` goes into `message_usage` ([usage.md](usage.md)). A failed or
cancelled result also sends `ReleaseTask`, so the worker drops that working copy and a retry starts afresh.

A success without changes goes to review too, by its report: a question or an experiment may need none, and only a person can tell that from
work left undone. Without a report there is nothing to judge, so it fails; that is also what a worker too old to send one gets.

## Assignment numbers and reconciliation

Every assignment of a task (the scheduler's, so also after a requeue, retry or re-planning) raises
`tasks.assignment`; `AssignTask` carries it, the worker keeps it in `local_tasks` and puts it on every event, and
`WorkerEventApplier` ignores a progress or result event older than the task's number, next to the owner check. That
fences a run the master replaced on the same worker; `TaskUsage` is exempt, as spent tokens count whoever spent
them. `CancelTask` and `ReleaseTask` may name an assignment, and the worker then acts only on the copy it holds under
that number; they are never numbered by the master's own control paths.

`WorkerReconciler` runs on every registration and acts on differences, each logged in the task's log as
`Reconciled`:

- A task assigned to the worker, in `Assigned` (with a `Started` since the last assignment), `Running` or
  `Stopped`, that the worker does not hold goes back to `Queued` (or ends as its forge decided, if
  `end_status` is pending); one `InReview` stays so, detached from
  the worker as when it is removed (a later changes-requested review queues it).
- A task `Assigned` with no `Started` yet is no difference: its `AssignTask` is still in the worker's queue, also
  when the worker holds an older number of it.
- A task the worker holds that the master re-planned, ended, deleted, does not know, or numbers differently gets
  `CancelTask` and `ReleaseTask` for the number the worker reported (`ReleaseTask` alone for a task that has ended). This is also how a removed worker that registers
  again drops the working copies it kept.

## The task log

What the worker reports and every step the master takes with a task (assignment, stop, continue, requeue, cancel,
retry, review sent back, merge, accept, decline) go into `task_events` through `TaskEvents`, in the transaction of the change they
record.

## The conversation

`TaskChat` (`GET /tasks/{id}/chat`, `POST /tasks/{id}/messages`) shows the log as a conversation with the agent and gives it what a person writes, which is
kept in the log too (`PersonMessage`). Such a message is nothing that happened to the task, so whatever goes by the last event has to leave it out.

- The state of the task decides how a message gets to the agent: with the prompt of its next session (queued), with `TellAgent` (assigned,
  running), by carrying the task on (stopped) or by sending it back (in review). The last two set an agent to work, so they need the caller's word (`resume`).
- A message is unread until its worker reports it read or, given with a prompt (`with_prompt`), until the session starts. What is
  unread when a run ends goes with the next one: a success with unread messages goes back to work at once instead of waiting in review, and
  the end of a session makes what it was given and never read due again.
- The sender names a message, so that one sent again for want of an answer reaches the agent once.

## Sessions and runs

Each assignment of a task is a session of its own (`task_sessions`, numbered by the assignment), and what is true of a session only
is kept there, not with the task: the worker, the agent's own session id, a stop not yet confirmed. The number identifies it, since the
agent tells its id only once it runs, or never. The task's worker is that of its open session, of which there is at most one; without one nobody has the
task. A session ends (`end_reason`) with its task, when the task is queued again, or when its worker is lost, and stays until the task is deleted, so
that it can be told where each attempt stopped.

`SessionRuns` keeps in `session_runs` what each run came to, with the agent's whole last message as its report; the log cuts it. The task's own row
and `task_changes` hold only the present state, and a retry clears them.

- A session has a run for each time it was sent back or continued. Runs are numbered through the whole task, as `get_task_run` asks for them;
  those from before sessions were kept name none.
- A run is written when its result arrives and never changed. One that brings none, as its worker was removed, is only in the log.
- The commits of a run may be gone from the branch, since runs of a task share it and a later one may rewrite it.

## Stop, continue, requeue, cancel

`TaskControl` (`POST /tasks/{id}/stop|continue|requeue|cancel`, buttons in the overview in Herdr) stops a queued, assigned
or running task: it becomes `Stopped` at once and `CancelTask` goes to its worker, whose cancelled result
(the session's `stop_pending` until it arrives) says the run ended; the worker pushes nothing and keeps the working copy. Only then
are Continue (`ContinueTask`; queued again if no session started), Back to the queue (`ReleaseTask`, `Queued`) and
Cancel (`ReleaseTask`, `Cancelled`) possible. A task in review is accepted, sent back or declined instead
([forge.md](forge.md)).

## Retry

A failed or cancelled task is queued again by `TaskStore.RetryAsync` (`POST /tasks/{id}/retry`, a button in the
overview in Herdr), never from the issue; a note given with it goes into `tasks.pending_message`, which the scheduler appends
to the next session's prompt as it stands (a review for a task whose worker is gone goes there too).

## Deletion

`TaskDeletion` (`DELETE /tasks/{id}`, `delete` of the MCP `control_task`) removes a draft or a `Done`, `Failed` or `Cancelled`
task with its events, runs, changes and repositories in one transaction, and sends `ReleaseTask` if it had a
worker; its `message_usage` rows stay (no foreign key to `tasks`), so what was spent is still known. The issue of a deleted
task or draft is not taken again for its label ([forge.md](forge.md)).
