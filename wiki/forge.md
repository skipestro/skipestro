---
title: Forge Flow
---

Code in `Forges/`. `ForgeSyncService` runs `ForgeSynchronizer` in rounds. `ForgejoAdapter` is the only
`ITaskSource`/`IForge`; `IForgeRegistry` maps catalog repositories to adapters.

## Issues become tasks

Open issues assigned to the master's forge user (the owner of its token) are imported as tasks, once per issue.
`repo:<member>` labels pick a workspace task's members, a `model:<name>` label the model it runs on, else
`Master:WorkspaceModel` for a root task with members or `Master:DefaultModel`, carried by `AssignTask`.

## Pull requests

A pull request (`IForge`) is opened per pushed change of a task in review into the task's base branch; each
description is kept linking the issue (`Closes #N` in the issue's repository) and the sibling pull requests.
Checking pull requests:

- all merged → `Done` + `ReleaseTask`, and the issue is closed;
- one closed unmerged → `Cancelled` + `ReleaseTask`, with what was merged in `tasks.error`;
- new changes-requested reviews → `ContinueTask` to the same worker's session, grouped by repository, or back to
  the queue with the reviews in the prompt if the worker was removed.

## Issue comments

Each issue is told of its task's state by comments, the questions of each round among them (`issue_reported` =
`questions:<round>`).

## Where the state lives

The state lives in SQLite only, no labels carry it; a failed or cancelled task is retried from the web UI, never
from the issue ([tasks.md](tasks.md)). Forge calls are outside transactions and repeatable;
`tasks.issue_reported`, `task_changes.pr_number` and `task_changes.pr_body` record what is done.
