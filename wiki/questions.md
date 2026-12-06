---
title: Questions to a Person
---

## The agent asks

The session gets an in-process MCP tool, `mcp__agentswarm__ask_person` (`questions.py`), in place of Claude Code's
own `AskUserQuestion`: it checks the agent's questions (1–4, each with 2–5 options, exactly one recommended unless
`multi_select`) and tells it to end its turn, and the sidecar's `result` carries them as `questions`.

The worker reports a session that asked a person questions as `AwaitingAnswers` with them, pushing nothing and
keeping the working copy and session for the `ContinueTask` with the answers.

## The master waits

`WorkerEventApplier` moves the task to `AwaitingAnswer` with the agent's questions stored as a new round in
`task_questions`. A task awaiting answers leaves its worker free, waits with no time limit and may be requeued or
cancelled instead.

## A person answers

`TaskQuestions` (`POST /tasks/{id}/answers`, the task page's form, the MCP tool `answer_questions`) takes an answer
to every open question and sends the answers as `ContinueTask` to the session that asked (`Assigned`), or queues
the task with them in `pending_message` if its worker was removed.

A question of kind `BranchName` names a branch: [branch-names.md](branch-names.md). How the task page shows the
questions is in [web-ui.md](web-ui.md); how an issue is told of them, in [forge.md](forge.md).
