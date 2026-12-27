---
title: Task Branch Names
---

Each repository of a task gets its task branch in `task_repositories`, named once for every run of the task: the
name given (`branches`), else the one `BranchNames` makes from the repository's `BranchTemplate` or
`Master:BranchTemplate` (`{issue}`, `{slug}`, `{taskId}`, `{shortId}`, `{repo}`).

A template that cannot name it (no value for a placeholder, a title mostly not in Latin letters, an empty slug, a
name too long, invalid or another task's in the repository, case ignored, since a branch is a file in a clone on
Windows) keeps no task from being created: the branch gets `BranchNames.Fallback`, `agent/{issue}-{slug}-{shortId}` without the
parts there are none of, and a `BranchUnnamed` event says why. Many tasks never push their branch, so its name is not worth a refusal.

A name that was given and does not do is refused with the reason, as whoever gave it counts on it.

The given names of a draft are checked before its issue is assigned to the master's user: the import queues the draft of an
assigned issue as it stands, so a refusal after that would start the task without the spec it was queued with.
