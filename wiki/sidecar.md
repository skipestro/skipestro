---
title: The Sidecar
---

## Protocol

One JSON line on stdin starts the session (snake_case options); stdout carries JSON-line events
(`session_started`, `message`, `tool_use`, `usage` — see [usage.md](usage.md) — then one final `result` / `error` /
`cancelled`). A `cancel` line or stdin EOF stops it; logs go to stderr. `SidecarAgentRuntime` turns an exit
without a final event into an error.

The session's own tools: `mcp__agentswarm__ask_person` ([questions.md](questions.md)) and, given
`unnamed_branches`, `mcp__agentswarm__propose_branch_name` ([branch-names.md](branch-names.md)). Tests run a fake
that speaks the same protocol ([testing.md](testing.md)).

## The agent's prompt and settings

The session runs on Claude Code's own system prompt with `AgentRules.SystemPrompt` appended (unattended, stay in
the working copy, commit but never push, no fetch: `origin/*` is as fresh as the run's start) and loads project
settings only (`setting_sources=["project"]`), so the repository's CLAUDE.md counts and the settings of the account
the worker runs as do not.
