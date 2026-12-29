---
title: Sessions in herdr Terminals
---

A worker runs its sessions in terminals of herdr-core (`hc`), so that a person can watch one in the Herdr
app, answer it and take over (`Agents/Hc`). It always
uses the `hc` of its own machine and account, so only that account's Herdr (or one connected to it as a machine) shows
the terminals. The label `skipestro.task` carries the task's title for the [panel](herdr-panel.md) to name the tab by.

## Agents

The agents a worker can run are set up in its settings (`Agents`), which only a person or an agent's component changes, and
reported to the master at registration among the worker's components, each with what keeps it from running. The names are the same on every worker, as
tasks ask for them. What is the same for all, the terminal and the course of a turn, is in `HcAgentRuntime`; what an
agent needs of its own, its command line, folder, credentials and transcript, is behind `ITerminalAgent`. This rests on the agent having Claude Code's
hooks, by event names and fields. `Hc:Environment`, laid over the variables of the worker's components, goes to every agent's sessions, since these inherit herdr-core's environment and
not the worker's.

## A turn is a terminal

Each turn gets a terminal of its own, closed when the turn ends; the next one resumes the session in a new one. A
terminal kept open would let a person change the working copy while its commits are pushed, and would hold its
folder on Windows. Terminals carry the label `skipestro.worker`; those a crashed worker left are closed at its start and
before each run, never picked up again.

The turn ends with the session's `Stop` hook.

## What the agent writes and is told

The text comes from the `MessageDisplay` hook, which both agents have but fill differently: Claude Code gives each new piece with its number and waits
for the hook before it shows the piece, Qwen Code gives all there is so far and runs the hooks beside each other, so that an older one may end last.
`TurnEvents` puts either together and holds back what comes after an unfinished message, so that a question does not come before the text that leads to it.
Claude Code often reports a short text only after the tool calls of the same response, and no id ties a call to its text. So a call waits a moment for one
that may still come; waiting longer would take the text of the next response for it.

Only Qwen Code takes a message in the midst of a turn, from a file it watches (`--input-file`). `hc send` is no way to do it: it types into the
composer, where the text may stay unsent although herdr-core reports success. That a message was read is told by `UserPromptSubmit`, whose prompt is
compared with the messages handed over, since the agent gives them no id. Whatever is unread when the turn ends, with Claude Code everything, begins one more turn.

## Questions to a person

The agent asks in the terminal, as it always does, and its turn goes on once answered. Until then the task stays
`Running` and the worker takes no other. The master learns of it only from the messages in `TerminalWait`, by which the
[overview](herdr-panel.md) lists the task under "Needs your attention". A question asked in the final message instead of through
the agent's question tool counts as finished work.

## Hooks, not status

The session's hooks run the worker's own program (`Skipestro.Worker hook <folder>`), which leaves their input as files
the worker collects. herdr-core's own status is not used: Claude Code does not report it in every configuration.

Qwen Code runs its subagents in the background unless `agents.defaultBackground` is off: the turn's `Stop` would come before
they end.

## Starting without anyone at the terminal

In a terminal Claude Code asks whether to trust the folder, whether to import files outside it and whether to use an
API key. `ClaudeFolder` writes the answers beforehand into a configuration folder of the worker's own
(`CLAUDE_CONFIG_DIR`, by default `claude/` next to the worker's database). These are undocumented keys of
`.claude.json`: when a new version of Claude Code asks something else, no session starts, and the task fails after
`Hc:StartTimeout` with what the terminal shows.

## The agent's prompt and settings

A session of Claude Code runs on its own system prompt with `AgentRules` appended (stay in the working copy, commit but never
push, no fetch: `origin/*` is as fresh as the run's start; the [tools](worker.md) of the worker) and loads project settings only (`--setting-sources project`),
so the repository's CLAUDE.md counts and the settings of the account the worker runs as do not.

What is appended goes in a file of the turn's own folder, since a command line on Windows is limited and the task's prompt needs
the room. Qwen Code takes such text only as an argument, so there the file is one of its context files, found in an included
directory; not in `QWEN_HOME`, which all sessions share.

Qwen Code gets a folder of the worker's own too (`QWEN_HOME`, by default `qwen/` next to the database), where a person may
keep further settings. What the worker decides comes in a file per session, read as the machine's settings, which win over
all others. It reads `QWEN.md`, `AGENTS.md` and `CLAUDE.md` of the repository.
