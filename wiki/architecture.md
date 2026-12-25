---
title: Architecture
---

## Projects

`Contracts` (envelope, message records, subjects) ← `Messaging` (SQLite, outbox/inbox, NATS) ← `Master`
(ASP.NET minimal API) and `Worker` (generic host).

- How nodes talk: [messaging.md](messaging.md).
- The master: [tasks.md](tasks.md), [forge.md](forge.md), [web-ui.md](web-ui.md), [mcp.md](mcp.md).
- The worker: [worker.md](worker.md), [hc-runtime.md](hc-runtime.md).
- Across both: [branch-names.md](branch-names.md), [usage.md](usage.md).

## Schemas

Each node has its own SQLite file with embedded migrations: `MessagingSchema` (version 1) plus `MasterSchema` /
`WorkerSchema` (from version 10). Add a new numbered migration; never edit an applied one.

## Configuration binding

Configuration binding appends to pre-filled collections, so option classes start lists and dictionaries empty and
defaults live in `appsettings.json`. The agent's
allowed tools are the exception (`AgentOptions.Bind`): files are merged list item by list item, so a node that allows fewer
tools than the default would keep the rest of them. Where a node's configuration comes from is in
[deployment.md](deployment.md).
