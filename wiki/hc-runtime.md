---
title: Sessions in herdr Terminals
---

A worker runs its sessions as Claude Code in terminals of herdr-core (`hc`), so that a person can watch one in the Herdr
app, answer it and take over (`Agents/Hc`). It always
uses the `hc` of its own machine and account, so only that account's Herdr (or one connected to it as a machine) shows
the terminals. The label `agentswarm.task` carries the task's title for the [panel](herdr-panel.md) to name the tab by.

## A turn is a terminal

Each turn gets a terminal of its own, closed when the turn ends; the next one resumes the session in a new one. A
terminal kept open would let a person change the working copy while its commits are pushed, and would hold its
folder on Windows. Terminals carry the label `agentswarm.worker`; those a crashed worker left are closed at its start and
before each run, never picked up again.

The turn ends with the session's `Stop` hook.

## Questions to a person

The agent asks in the terminal, as Claude Code always does, and its turn goes on once answered. Until then the task stays
`Running` and the worker takes no other. The master learns of it only from the messages in `TerminalWait`, by which the
[overview](herdr-panel.md) puts the task under "Needs you". A question asked in the final message instead of through
`AskUserQuestion` counts as finished work.

## Hooks, not status

The session's hooks run the worker's own program (`AgentSwarm.Worker hook <folder>`), which leaves their input as files
the worker collects. herdr-core's own status is not used: Claude Code does not report it in every configuration.

## Starting without anyone at the terminal

In a terminal Claude Code asks whether to trust the folder, whether to import files outside it and whether to use an
API key. `ClaudeFolder` writes the answers beforehand into a configuration folder of the worker's own
(`CLAUDE_CONFIG_DIR`, by default `claude/` next to the worker's database). These are undocumented keys of
`.claude.json`: when a new version of Claude Code asks something else, no session starts, and the task fails after
`Hc:StartTimeout` with what the terminal shows.

## The agent's prompt and settings

The session runs on Claude Code's own system prompt with `AgentRules` appended (stay in the working copy, commit but never
push, no fetch: `origin/*` is as fresh as the run's start) and loads project settings only (`--setting-sources project`),
so the repository's CLAUDE.md counts and the settings of the account the worker runs as do not.
