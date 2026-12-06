---
title: The Worker
---

## Accepting and running tasks

`WorkerCommandApplier` stores an assigned task in `local_tasks` (`Pending`). `TaskExecutor` runs pending tasks one
at a time, oldest first. Tasks left `Running` by a shutdown are reset to `Pending` at start. No failure of an
executor round stops the worker.

Before every task the worker adds the machine's and user's PATH, re-read from the registry, to its own
(`SearchPath`), since a service keeps the environment it started with.

## The working copy

`GitWorkspaceManager` keeps one bare clone per repository under `cache/` and a worktree per task under
`tasks/<taskId>` on the task branch ([branch-names.md](branch-names.md)). Commits are by the given author with the
worker id added to its name, set in the cache's config. Members go inside the root's worktree and are listed in the
root cache's `info/exclude`.

## Provisioning hooks

Each repository's `provision-worker` hook (`RepositoryHooks`) is read from the base branch in the cache and run by
`pwsh`, one at a time, with `Worker:HookTimeout`; it is skipped while its blob id matches `provisioned_hooks`. A
failure fails the task before the session.

## The session

The executor streams `IAgentRuntime` events as progress and each model response's tokens as `TaskUsage` at once
([usage.md](usage.md)), reports a session that asked a person questions as `AwaitingAnswers`
([questions.md](questions.md)), and gives the session one more turn if it left changes uncommitted.

## Pushing and reporting

It pushes the branches that moved past their base (a rewritten one with `--force-with-lease` against the cache's
remote-tracking ref, so only a branch nobody else moved is replaced) and reports the result with the pushed
changes — all via the outbox.

## Releasing

A released working copy that cannot be removed yet (a process of the ended session still holds it) stays
`Releasing` and is tried again after `TaskExecutor.ReleaseRetryDelay`.
