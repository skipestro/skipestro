---
title: The Worker
---

## Accepting and running tasks

`WorkerCommandApplier` stores an assigned task in `local_tasks` (`Pending`). `TaskExecutor` runs pending tasks one
at a time, oldest first. Tasks left `Running` by a shutdown or a crash are reset to `Pending` at start and go on in their
working copy as it is; a session that had started is resumed and told of the interruption, not given its task anew, which
would have it start over. After a crash the session's terminal lives on unwatched until then. No failure of an
executor round stops the worker.

Before every task the worker adds the machine's and user's PATH, re-read from the registry, to its own
(`SearchPath`), since it keeps the environment it started with.

## The working copy

`GitWorkspaceManager` keeps one bare clone per repository under `cache/` and a worktree per task under
`tasks/<taskId>` on the task branch ([branch-names.md](branch-names.md)). Commits are by the given author with the
worker id added to its name, set in the cache's config. Members go inside the root's worktree and are listed in the
root cache's `info/exclude`.

The worker's own git commands run no git hooks: the agent works in the same repository and could leave one there. Git LFS sends its files by such a
hook, so without it a push succeeds and the files are lost with the working copy; a repository that uses it is therefore refused, before the session
and again before the push. The agent's commits do run the hooks a repository sets up.

## Components

`ComponentChecker` looks at the folders of components, `WorkerMessagingService` at regular intervals has it do so and registers again
if anything changed, since a tool such as Docker can stop at any time. Checks run beside a running task and more than once, so a check must
change nothing.

A component with the name of an agent in the settings is that agent's program and is reported as one with it. A component is what
the master schedules by and several repositories may share; what one repository alone needs belongs into its hook.

Sessions are told of every tool that is installed, ready or not: a resumed session of Claude Code keeps the system prompt it began
with, and the agent finds out by itself what does not work. So a `usage.md` has to name the variables it speaks of; the worker does not
list them, as only a check that succeeds tells them.

Components name their icons by hash, and the registration carries the icons once beside them: the master is asked for the list of workers every few
seconds, for an icon only when somebody lacks it. All icons of a worker together are kept well below NATS' limit for a message, since a
registration above it would keep the worker out of the swarm for the sake of a picture.

## Signing in to the remote

The scheme of the clone URL in the catalog decides. Over SSH git uses the worker's key. For an `https://` URL the worker asks the master (`MasterGitSignIns`)
before each command that talks to the remote, since a session may outlast a token, and the master gives a token only for a repository of a task the
worker is at work on. A forge that makes none, Forgejo or GitHub with a user's token, leaves git to what the machine has.

Git gets the password from a variable of its own process, through a credential helper given on its command line, for the forge's address only. It is
never in a URL or a config: those stay, and the agent's session runs in the same repository. The machine's own credential helpers are taken out, as they would keep it.

## Provisioning hooks

Each repository's `provision-worker` hook (`RepositoryHooks`) is read from the base branch in the cache and run by
`pwsh`, one at a time, with `Worker:HookTimeout`; it is skipped while its blob id matches `provisioned_hooks`. A
failure fails the task before the session. Never take a hook from a task branch: the agent can change that one, and
the hook runs outside any session.

## The session

Sessions run in [herdr terminals](hc-runtime.md).

The executor streams `IAgentRuntime` events as progress and each model response's tokens as `TaskUsage` at once
([usage.md](usage.md)), and gives the session one more turn if it left changes uncommitted.

What a person writes to the agent waits in `local_messages` until it is read ([hc-runtime.md](hc-runtime.md)). What came too late for a run is dropped with it
and not kept for the next one: only the master knows whether there will be one, and gives it again.

The worker never commits on the agent's behalf, so no commit in a foreign style reaches a repository's history:
changes still uncommitted after that turn fail the task. The author's email is the forge account's own, so the forge
links the commits to it.

A suspended, stopped or reviewed task resumes on the worker that ran it, since Claude Code keeps the session's transcript
on that machine, filed under the working directory: that is why the working copy is kept until the task ends. A task
re-planned elsewhere starts a new session from the pushed branches.

## Pushing and reporting

It pushes the branches that moved past their base (a rewritten one with `--force-with-lease` against the cache's
remote-tracking ref, so only a branch nobody else moved is replaced) and reports the result with the pushed
changes — all via the outbox.

A remote that cannot be reached, at the push or while the working copy is prepared, fails nothing: the run waits and
tries again without a limit, and the task's log says so once. So it does while the master has no token to give (below); one it refuses fails the task. A failed task's working copy is released, so commits not
yet pushed would go with it. Whether git failed for want of a connection is read from its words
(`RemoteUnreachableException`), as its exit code does not tell; a refusal still fails the task.

## Registration and stale tasks

`WorkerMessagingService` registers at start-up and again on every `ConnectionOpened` after the first, listing each
`local_tasks` row (except those `Releasing`) with its assignment number. A `ReleaseTask` that arrives while a run is
still being stopped (the master's answer to a task it replaced) is kept in `release_pending`: the run's end then
leaves the row `Releasing` instead of `Finished`, and the executor drops the working copy. A pending task is released
at once. A newer assignment of a task that is pending replaces it; one that arrives during a run stops the run and is kept in
`replacement`, and starts (`Pending`) when the run ends, overriding a release. One that is not newer is logged and
dropped.

## Releasing

A released working copy that cannot be removed yet (a process of the ended session still holds it) stays
`Releasing` and is tried again after `TaskExecutor.ReleaseRetryDelay`.

## Known security trade-offs

Every task on a worker runs as its one account, in a mode that lets the agent edit files (`acceptEdits` for Claude
Code) and run any command, since nobody may be there to approve a request. So only the prompt keeps an agent out of
other tasks' working copies and the repository caches, and the agent can read the worker's settings and with them the
credentials of every agent on it. Forge and
tracker API tokens therefore stay on the master; a worker holds only its SSH key and its agents' credentials. A token for git is there only while a
command runs, but an agent set on it could still get at one, as it runs as the same user; it is then good for one repository's code and for an hour.
