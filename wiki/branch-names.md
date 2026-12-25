---
title: Task Branch Names
---

Each repository of a task gets its task branch in `task_repositories`, named once for every run of the task: the
name given (`branches`), else the one `BranchNames` makes from the repository's `BranchTemplate` or
`Master:BranchTemplate` (`{issue}`, `{slug}`, `{taskId}`, `{shortId}`, `{repo}`).

A template that cannot name it (no value for a placeholder, a title mostly not in Latin letters, an empty slug, a
name too long, invalid or another task's in the repository, case ignored, since a branch is a file in a clone on
Windows) depends on who asks:

- `POST /tasks`, `POST /tasks/{id}/queue` and the MCP tools refuse with the reason, since the caller, usually an agent that
  worked out the task with a person, can give a better name than any fallback.
- An imported issue and a draft queued on its page (`nameAnyway`) have nobody to ask, so they get `BranchNames.Fallback`,
  `agent/{issue}-{shortId}`, with a `BranchUnnamed` event that says why.

The names of a draft are checked before its issue is assigned to the master's user: the import queues the draft of an
assigned issue as it stands, so a refusal after that would start the task without the spec it was queued with.
