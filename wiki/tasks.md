---
title: Tasks on the Master
---

## Creation and the working copy

`POST /tasks` → `Queued`. `TaskTargets` works out the task's working copy from the catalog (a repository alone, or
a workspace's root with members, defaults and test dependencies) into `task_repositories`, each with its task
branch ([branch-names.md](branch-names.md)). `CatalogValidator` stops the master from starting with a catalog whose
workspaces point at nothing.

## Scheduling

`Scheduler` (on a timer) picks a registered, online worker that serves every one of those repositories, runs no
other task and reported a way to sign in to Claude (`RegisterRequest.AgentAuth`, worked out by the worker's
`AgentCredentials`), sets `Assigned` and enqueues `AssignTask` in one transaction. `AssignTask` carries the
workspace layout appended to the prompt, and per repository its branch, or why it has none, and the forge user the
master acts as (`IForge.GetCommitAuthorAsync`) as the author of the agent's commits.

An assignment never expires: a task stays with its worker until it ends or a person takes it away, so a worker that
drops off the network picks its tasks up where it left them. Heartbeats only show a worker online or offline; one
offline past `Master:WorkerLostAfter` is listed on the dashboard for a person to wait out or remove, which re-plans
its tasks. Do not add a lease that re-plans on its own.

## Worker events

`WorkerEventApplier` applies `TaskProgress` / `TaskResult` (ignoring events from a worker that does not own the
task) and moves the task to `Running`, then `InReview` / `Failed` / `Cancelled`, or `AwaitingAnswer`
([questions.md](questions.md)). A `TaskUsage` goes into `message_usage` ([usage.md](usage.md)). A failed or
cancelled result also sends `ReleaseTask`, so the worker drops that working copy and a retry starts afresh.

## The task log

What the worker reports and every step the master takes with a task (assignment, stop, continue, requeue, cancel,
retry, review sent back, merge) go into `task_events` through `TaskEvents`, in the transaction of the change they
record.

## Stop, continue, requeue, cancel

`TaskControl` (`POST /tasks/{id}/stop|continue|requeue|cancel`, buttons on the task page) stops a queued, assigned
or running task: it becomes `Stopped` at once and `CancelTask` goes to its worker, whose cancelled result
(`stop_pending` until it arrives) says the run ended; the worker pushes nothing and keeps the working copy. Only then
are Continue (`ContinueTask`; queued again if no session started), Back to the queue (`ReleaseTask`, `Queued`) and
Cancel (`ReleaseTask`, `Cancelled`) possible.

## Retry

A failed or cancelled task is queued again by `TaskStore.RetryAsync` (`POST /tasks/{id}/retry`, a button in the
web UI), never from the issue; a note given with it goes into `tasks.pending_message`, which the scheduler appends
to the next session's prompt as it stands (a review for a task whose worker is gone goes there too).

## Deletion

`TaskDeletion` (`DELETE /tasks/{id}`, a Delete button on the task page) removes a `Done`, `Failed` or `Cancelled`
task with its events, decisions, changes and repositories in one transaction, and sends `ReleaseTask` if it had a
worker; its `message_usage` rows stay (no foreign key to `tasks`), so the usage statistics do not change. A task from
an issue that is still open and assigned to the master's user is imported again.
