---
title: Architecture
---

## Projects

`Contracts` (envelope, message records, subjects) ← `Messaging` (SQLite, outbox/inbox, NATS) ← `Master`
(ASP.NET minimal API) and `Worker` (generic host). `Forges` holds what the master asks of a forge; each kind of forge has
an adapter in a project of its own (`Forges.Forgejo`, `Forges.GitHub`), which knows neither the master nor another adapter. Only `MasterApp` names the adapters, to
register them. `Forges` leaves `Contracts` alone, so that the protocol between nodes and the adapters change apart. `Cli`, the `agentswarm` command, knows the master by its HTTP API
and, for components, the object store of its NATS; it also replaces the installed master ([deployment.md](deployment.md)), for which it
uses the releases of `Messaging` and reads the master's database file.

- How nodes talk: [messaging.md](messaging.md).
- The master: [tasks.md](tasks.md), [forge.md](forge.md), [herdr-panel.md](herdr-panel.md), [mcp.md](mcp.md).
- The worker: [worker.md](worker.md), [hc-runtime.md](hc-runtime.md).
- Across both: [branch-names.md](branch-names.md), [usage.md](usage.md).

## Schemas

Each node has its own SQLite file with embedded migrations: `MessagingSchema` (version 1) plus `MasterSchema` /
`WorkerSchema` (from version 10). Add a new numbered migration; never edit an applied one.

## The catalog

Repositories, workspaces and forges are in the master's database, so that changing them takes neither administrator rights nor a restart
(`Catalog/`); its settings hold what belongs to the installation.

- `ICatalog.Current` is the catalog at one moment. Take it once for work that has to be consistent, and never keep it: a service
  that lives by it waits for the next with `ChangedAsync`. `MasterOptions` has the same collections only to be taken over from the settings, once,
  by a database that never had a catalog.
- Forge tokens are encrypted with DPAPI for the account the master runs as, since other users can read the database. So a database
  moved to another machine or account needs its tokens anew. Linux has nothing like it, which is what development and CI run on: there the
  token stays in the settings, and goes only to the address it stands beside.
- No answer of the API has a token, and a forge whose address changes needs its token given again: else whoever reaches the API could have it sent
  to a server of their own.
- What unfinished tasks need is neither removed nor moved to another project. A repository that comes back under its old name with
  another project passes over issues whose numbers its earlier tasks have.

## Configuration binding

Configuration binding appends to pre-filled collections, so option classes start lists and dictionaries empty and
defaults live in `appsettings.json`. An agent's
allowed tools are the exception, with defaults in its code: files are merged list item by list item, so a node that allows fewer
tools than the default would keep the rest of them. So are the agents themselves (`Agents`): one named in
`appsettings.json` could not be taken out by a node's own settings. Where a node's configuration comes from is in
[deployment.md](deployment.md).
