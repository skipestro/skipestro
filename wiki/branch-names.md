---
title: Task Branch Names
---

## Named on the master

Each repository of a task gets its task branch in `task_repositories`, named once for every run of the task: the
name given (`branches`), else the one `BranchNames` makes from the repository's `BranchTemplate` or
`Master:BranchTemplate` (`{issue}`, `{slug}`, `{taskId}`, `{shortId}`, `{repo}`). Tasks from before the names have
`agent/<taskId>`.

A template that cannot name it (no value for a placeholder, a title mostly not in Latin letters, an empty slug, a
name too long, invalid or another task's in the repository, case ignored, since a branch is a file in a clone on
Windows) leaves it unnamed with the reason in
`branch_reason` and a `BranchUnnamed` event, and its agent proposes names for a person to choose from. `AssignTask`
carries per repository its branch, or why it has none.

## Proposed by the agent

While a branch has no name, the worker heads the prompt with what the agent is to do first (propose names, with the
reason) and fails a session that proposes none even after one more turn asking for them. Sessions in herdr terminals
cannot propose names, so there the task fails at once ([hc-runtime.md](hc-runtime.md)).

A sidecar start listing `unnamed_branches` (repository and reason) adds `mcp__agentswarm__propose_branch_name`: up to
five names for one of those repositories, the first recommended, become a question of kind `branch_name` with the
reason in its context.

## Chosen by a person

A question of kind `BranchName` is stored as such only for a repository of the task whose branch has no name. Its
answer ([questions.md](questions.md)) names that branch: the note of the answer as a name of the person's own, else
the chosen option's label, checked as `BranchNames` checks a given name; the name goes into `task_repositories` and
to the worker in `ContinueTask.Branches`.

## On the worker

The worktree is on the task branch the master named, `agent/<taskId>` while it has none, reused if it exists and
moved to the name once given (renamed, or onto the remote's branch of that name if nothing was done yet).
