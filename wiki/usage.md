---
title: Token Usage and Cost
---

## Counted in the sidecar

The sidecar sends a `usage` event with one model response's tokens by kind, once per change of them, since the
messages of a response repeat its usage. A response's messages carry its usage from before the model finished, so
their output tokens fall short: the session streams partial messages (`include_partial_messages`) and
`ResponseStreams` sends the final counts from each response's `message_delta`, the main agent's and each
subagent's apart by `parent_tool_use_id`.

## Read from the transcript in herdr

A session in a terminal streams nothing, so `SessionUsage` reads the tokens from the transcript Claude Code writes (its
hooks name the file) and from the subagents' in `<session id>/subagents/`. Its lines carry a response's final counts,
unlike the messages above. The format is not documented: a transcript that cannot be read costs the task its token
counts, never the run. A worker started anew sends a resumed session's responses again, which the master counts once.

## Sent by the worker

The worker streams each model response's tokens as `TaskUsage` at once.

## Stored on the master

A `TaskUsage` (one model response's tokens, from any worker, since tokens spent stay spent) goes into
`message_usage`, keyed by task and message id and keeping the larger count of each kind, with its cost in
millionths of a dollar reckoned by `UsagePricing` from `Master:Pricing` (per model id, else the longest id it
starts with; none, no cost). A task's tokens and cost are summed from there. Deleting a task keeps its rows
([tasks.md](tasks.md)).

## Shown in the UI

The task page shows each run with the tokens and cost of the model responses recorded since its worker started it
(both stamped by the worker's clock).

The usage page (`/ui/usage`) shows `UsageReport`'s summary of `message_usage` for a `UsagePeriod` (`?period=`) by
hour or day (`?by=`): SQL sums per UTC hour and model, the hours land in the master's time zone, and `UsageChart`
makes the stacked bars of tokens by kind with the cost as a line (round ticks on both axes; the cost axis takes no
tick format in Fluent UI Charts 5.1.0, so below a dollar it reads in thousandths, `25m`, a known limitation left as
is). Its period and grouping switches are plain links, since `FluentTabs` calls back while it is torn down.
