---
title: Token Usage and Cost
---

## Read from the transcript

A session in a terminal streams nothing, so `ClaudeUsage` reads the tokens from the transcript Claude Code writes (its
hooks name the file) and from the subagents' in `<session id>/subagents/`. Its lines carry a response's final counts.
The format is not documented: a transcript that cannot be read costs the task its token
counts, never the run. `QwenUsage` does the same with Qwen Code's record of a session, whose lines have no
id of the response, so the line's own stands for it. A worker started anew sends a resumed session's responses again, which the master counts once.

## Sent by the worker

The worker streams each model response's tokens as `TaskUsage` at once.

## Stored on the master

A `TaskUsage` (one model response's tokens, from any worker, since tokens spent stay spent) goes into
`message_usage`, keyed by task and message id and keeping the larger count of each kind, with its cost in
millionths of a dollar reckoned by `UsagePricing` from `Master:Pricing` (per model id, else the longest id it
starts with; none, no cost). A task's tokens and cost are summed from there. Deleting a task keeps its rows
([tasks.md](tasks.md)).
