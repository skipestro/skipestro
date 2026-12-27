---
title: Architecture
---

## Projects

`Contracts` (envelope, message records, subjects) ← `Messaging` (SQLite, outbox/inbox, NATS) ← `Master`
(ASP.NET minimal API) and `Worker` (generic host). `Forges` holds what the master asks of a forge; each kind of forge has
an adapter in a project of its own (`Forges.Forgejo`), which knows neither the master nor another adapter. Only `MasterApp` names the adapters, to
register them. `Forges` leaves `Contracts` alone, so that the protocol between nodes and the adapters change apart. `Cli`, the `agentswarm` command, knows the master by its HTTP API
and, for components, the object store of its NATS. `Updater` replaces the installed master ([deployment.md](deployment.md)) and shares only the releases and the
database file with it.

- How nodes talk: [messaging.md](messaging.md).
- The master: [tasks.md](tasks.md), [forge.md](forge.md), [herdr-panel.md](herdr-panel.md), [mcp.md](mcp.md).
- The worker: [worker.md](worker.md), [hc-runtime.md](hc-runtime.md).
- Across both: [branch-names.md](branch-names.md), [usage.md](usage.md).

## Schemas

Each node has its own SQLite file with embedded migrations: `MessagingSchema` (version 1) plus `MasterSchema` /
`WorkerSchema` (from version 10). Add a new numbered migration; never edit an applied one.

## Configuration binding

Configuration binding appends to pre-filled collections, so option classes start lists and dictionaries empty and
defaults live in `appsettings.json`. An agent's
allowed tools are the exception, with defaults in its code: files are merged list item by list item, so a node that allows fewer
tools than the default would keep the rest of them. So are the agents themselves (`Agents`): one named in
`appsettings.json` could not be taken out by a node's own settings. Where a node's configuration comes from is in
[deployment.md](deployment.md).
