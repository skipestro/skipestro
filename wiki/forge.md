---
title: Forge Flow
---

What a forge means for the tasks is in the master's `Forges/`: `ForgeObserver` acts on what is seen there, `ForgePublisher` writes to
it, and `ForgeSyncService` runs both for each forge on its own, so that one that is slow or down holds up no other.
How to talk to a forge, and how and when to look at it, is in its adapter ([architecture.md](architecture.md)): an
`IIssueTracker`, an `IForge` and an `IForgeWatcher`, for which `PollingForgeWatcher` does unless the forge offers better. Neither Forgejo's nor GitHub's does.

An adapter turns every failure of its API, a timeout too, into a `ForgeException`: callers catch nothing else, so
any other exception stops work that has nothing to do with that forge. A timeout of `HttpClient` looks like a cancellation, which
is easily missed.

## What GitHub does differently

- Pull requests are issues too and come in the same list, so they are taken out of it.
- An issue moved to another repository redirects there. Redirects are not followed, or the issue would pass for one of this repository. A
  renamed repository answers all requests that way, and none of its issues are gone by that: the catalog has to be given the new name.
- What the bot has no right to is answered with 404.
- A limit on requests holds for the bot as a whole, and asking on makes it last longer. So the adapter sends nothing until it is over; it is told from
  a want of rights, a 403 as well, by the headers and the text.
- A repository with a merge queue takes no merge from the master: its pull requests are merged on GitHub.
- The bot cannot ask for changes on its own pull requests, so the tests against GitHub, with one user, leave reviews out.
- A GitHub App (`GitHubApp`) has a token for an hour, by its private key, and is told nothing of `user/repos`. Of the repositories it is installed for GitHub
  says `push: false` whatever its rights, so these are read from the token's `permissions`. A token is of one installation, that is of one
  account; an app installed for several is refused rather than one of them picked.
- An app also makes tokens for git on the workers (`IForge.SignInToGitAsync`, [worker.md](worker.md)), each for one repository and its code alone. The right
  to change workflows is asked for only where the app has it: GitHub refuses a token that asks for more than that, and without it a push that touches
  `.github/workflows`. GitHub goes on taking a withdrawn token for a while, so none is withdrawn; it ends after an hour. The projects of an app are therefore offered to the catalog with their HTTPS address, those of a user with the SSH one.

## Watching a forge

A watcher tells how things stand, never what has changed. So nothing needs to be delivered for certain, and there is no queue
between adapter and master: an observation that is lost or fails to be handled comes again. A watcher that leaves out what has not changed
(by `ETag` or `since`) has to tell everything anew from time to time, or a failure in the master would lose it for good.

An observation may also be out of date by the time it is handled, and a task's pull requests may be on several forges. So it only prompts:
before a task ends or goes back to work, the forges are asked anew, for all its pull requests. While one of them is down, nothing is decided.

The watcher deals with its forge's failures itself and its stream never ends; `ForgeSyncService` starts one anew that broke off all
the same, which is a fault to be mended.

When the catalog changes something about a forge (its settings, its repositories), it is followed anew: the loops before end after what they are doing, and
the new ones start once they have, so that no two of them write to one forge.

## Issues become drafts

An issue only ever becomes a draft ([tasks.md](tasks.md)); a person, or an agent on a person's word, queues it. By itself the master
takes the open issues with the label `Master:ImportLabel`, which is empty by default, so none. Who an issue is assigned to plays no part: a
GitHub App, unlike a user, may not be assignable, and nothing in the flow should need the bot to be a user.

Any other issue is taken on request, by its address or number (`IssueImport`, `POST /tasks/import`, MCP `import_issue`), also one whose task
was deleted. An issue has one task at most, so asked for again it answers with that. An address is matched with the forge's as the catalog has
it, so one under another name of the same forge has to be given as number and repository.

The label takes an issue once. Taken off, it ends nothing, and an issue whose task was deleted is not taken again for it
(`dismissed_issues`), or a deleted draft would be back within a minute.

The task is on the issue's repository, on the one a `repo:<name>` label names, or on the workspace of a `workspace:<name>` label; the issue
stays where it is and is closed there. An issue concerns its own repository, so a workspace without that repository is a mistake.
A `model:<name>` label picks the model, else `Master:WorkspaceModel` for a task on a workspace or `Master:DefaultModel`, carried by `AssignTask`.
`requires:<component>` labels add to what the task's worker must have; one that names no possible component is not
passed over, since the task would then run where it does not belong.

Labels that pick no target (of an unknown name, of several, of a workspace the issue is not in) keep the draft from being queued as it stands
rather than have it guess. The reason is the draft's `tasks.error`; the issue is not told, as nobody there asked for a task yet.

A draft is rewritten as its issue changes, with or without the label, and goes when the issue is closed or deleted. So does the task of an issue,
unless it is `Done` or `Cancelled`: it is `Cancelled` with that reason (see below).
Each missing issue is asked for on its own (`IIssueTracker.GetIssueAsync`), so a list the forge got wrong cancels nothing, and the task's pull
requests are checked first, since merging one with `Closes #N` closes the issue too and the task must end `Done`.
A retried task whose issue is still closed is cancelled again on the next round.

Without an import label only the repositories with an issue of an unfinished task are asked for their issues.

## Pull requests

A pull request (`IForge`) is opened per pushed change of a task in review into the task's base branch; each
description is kept linking the issue (`Closes #N` in the issue's repository, elsewhere its address) and the sibling pull requests.
The pull requests of every task that has not ended are checked, whatever its state, since one may be merged or
closed while a review is worked in or while the task is stopped:

- all merged (and no pushed change still waiting for its pull request) → `Done`, and the issue is closed;
- one closed unmerged → `Cancelled`, with what was merged in `tasks.error`;
- new changes-requested reviews, for a task in review only → `ContinueTask` to the same worker's session, grouped
  by repository, or back to the queue with the reviews in the prompt if the worker was removed.

A review is an instruction to the agent, and on a public repository anyone may write one. So an adapter leaves out those of people without
write access, and those their reviewer has lifted by approving since, which a new session would work in again. Forgejo does not let the bot
ask for the rights of others, but calls a decision that counts `official`, and dismisses it itself once its reviewer makes another. GitHub tells the rights, but keeps a review as it was.

A review is new to a session that was not given it as it reads now: `session_reviews` has the id and a hash of the text of each one
given, by session. An order of ids would not do, since a review may get its id when it is begun and be submitted after later ones. So

- an edited review is given again, and said to be edited. Lines are left out of the hash, as a forge may count them anew after a push;
- a session that starts afresh (a retry, a requeue) is given all reviews that still ask for changes, once its first run is in review;
- a task in review without a worker goes by what its last session was given, or worked-in reviews would queue it at once. A new
  review then takes all the others along into the next session's prompt.

## Comments in the conversation

Other comments than reviews asking for changes reach the agent only if a person picks them for a message ([tasks.md](tasks.md)). `TaskComments` lists all there are,
as `GET /tasks/{id}/comments`, apart from the conversation itself, which must not wait for a forge.

- Comments of strangers are among them, unlike reviews, since a person decides. So it has to be said who may write: GitHub tells, Forgejo does not (`MayWrite` null).
- A comment's id on the master holds a hash of its text, and a message names only ids. An author who edits a comment after it was picked thus
  cannot have the agent told what the person has not seen: the message is refused.
- Skipestro's own comments are known by their text, not by their author, as the master may be signed in as a person who comments too. A new kind of comment has to be added
  to `TaskReview.IsOwnComment`.
- A comment counts as sent to the task's last session only, as reviews do.

## Deciding from the master

`TaskReview` decides on a task in review without going to the forge (`POST /tasks/{id}/accept|send-back|decline`,
buttons in Herdr, MCP tools): accept merges its pull requests and ends it `Done`, send back is a review
whose remarks are also left as a comment (not the comments picked with them, which are there already), decline closes the pull requests and ends it `Cancelled`. The forge is
called first and the task changed after, so a decision that failed halfway is made by asking again.

- Only the commit the worker reported (`task_changes.commit_sha`) is merged; a branch someone moved is refused.
- The way of merging and deleting the branch follow the repository's own defaults on the forge. GitHub deletes the branch itself; its
  default way is that of the bot, which is the last one the bot used, if the repository allows it.
- Pull requests of several repositories cannot be merged as one: a refused one leaves the task in review with the
  others merged already, which the error names.
- Forgejo answers "try again later" both while it checks a fresh push and for a conflict; the adapter retries for
  about ten seconds and then calls it a conflict. GitHub tells the two apart.
- A task that changed nothing is decided on by its report ([tasks.md](tasks.md)). Sent back to a new session, it takes the report along,
  as no branch has it.
- A repository on no forge has nothing to merge: accepting ends the task and names the branch left.

## The master's own clones

`Diffs/` shows what a task changed (`GET /tasks/{id}/diff`) from a bare clone per repository in `clones/` beside the database, made when first
asked for. A clone rather than the forge's API: one way for every forge and for none, without the forge's limits on the size of a diff.

- A repository on a forge is read at the forge's own address with what the master signs in with (`IForge.GetGitRemoteAsync`), not at the catalog's URL,
  which is for the workers and may need their keys. That may be the master's own token, so unlike `SignInToGitAsync` it never leaves the master.
- One on no forge is read at the catalog's URL, over SSH with the key of the tunnels; the server has to let it in, and the error names it.
- A clone only reads and never pushes: branches are the workers' business.
- The commit of a deleted branch is fetched from its pull request (`refs/pull/<n>/head`, the same on Forgejo and GitHub).
- A file's diff is given for the task's present commit only. Comments are tied to line numbers, so those of another commit must not pass for them.
- The fetch outlasts the request: Herdr gives up before the first one of a large repository is through, and finds it done when it asks again.

## Ending a task from the forge

`TaskControl.EndFromForgeAsync` ends a task at once (`ReleaseTask` to its worker) unless its session runs. A running
one is stopped first (`CancelTask`), with the end it is to have kept in `tasks.end_status` / `end_reason`;
`WorkerEventApplier` applies that end on the worker's result, whatever its outcome, so the run's own result never
wins over the forge's decision, and the first decision made while it stops is the one kept. A person's stop, continue, requeue or cancel clears a pending end.

## What an issue is told

Nothing: write no comments on issues. Anybody may read those of a public repository, and what the master knows of a task (errors with a
hook's output or a terminal's screen, an agent's report) is for the person who gave it. An issue is only closed (`tasks.issue_closed`) once its task is done,
since the forge does so itself only for a pull request in the same repository. The pull request names the issue, which is how the issue's readers find it;
the comments there are a person's own words, from a review.

What a forge refuses, `ForgePublisher` tries again after a pause that doubles up to half an hour, for each task and step apart. The pauses are
kept in memory only: a restart of the master, or a change to the forge in the catalog, has everything tried at once.

## Where the state lives

The state lives in SQLite only, no labels carry it; a failed or cancelled task is retried from the master, never
from the issue ([tasks.md](tasks.md)). Forge calls are outside transactions and repeatable;
`tasks.issue_closed`, `task_changes.pr_number` and `task_changes.pr_body` record what is done.
