---
title: Architecture
---

## Projects

`Contracts` (envelope, message records, subjects) ← `Messaging` (SQLite, outbox/inbox, NATS) ← `Master`
(ASP.NET minimal API) and `Worker` (generic host). `sidecar/` is a separate Python package run by the worker as a
child process (`uv run --project ../../sidecar agentswarm-sidecar`).

- How nodes talk: [messaging.md](messaging.md).
- The master: [tasks.md](tasks.md), [forge.md](forge.md), [web-ui.md](web-ui.md), [mcp.md](mcp.md).
- The worker: [worker.md](worker.md), [sidecar.md](sidecar.md).
- Across both: [branch-names.md](branch-names.md), [questions.md](questions.md), [usage.md](usage.md).

## Schemas

Each node has its own SQLite file with embedded migrations: `MessagingSchema` (version 1) plus `MasterSchema` /
`WorkerSchema` (from version 10). Add a new numbered migration; never edit an applied one.

## Configuration binding

Configuration binding appends to pre-filled collections, so option classes start lists and dictionaries empty and
defaults live in `appsettings.json`. The worker's
`Agent` section is the exception (`AgentOptions.Bind`): installed settings files still carry its keys under `Sidecar`,
and a default in `appsettings.json` would win over them, so its defaults are in code. Where a node's configuration comes from is in
[deployment.md](deployment.md).
