---
title: Installed Nodes
---

## Windows services

`MasterApp` and `WorkerApp` run as the Windows services `AgentSwarm-Master` and `AgentSwarm-Worker` when started as
one (content root then = their own folder); the master serves `GET /health` and `GET /version`.

Each service runs as its own virtual account (`NT SERVICE\<name>`): no password to keep, and the worker's has no
administrator rights, since the agent runs commands as that account. Secrets (the master's forge tokens, the worker's
Claude key or token) go into the settings file, which only the service and administrators can read, never into the
service's environment, which every user can read. winget does not work inside a service, so a repository's hooks
install through tools that do (`dotnet-install.ps1`, `uv`, `npm`) or from downloads. NATS and the master listen on
localhost only until NATS has TLS and per-worker NKeys.

## A worker on another machine

Such a worker reaches NATS and the forge through SSH ports the master's machine forwards (`deploy/connect-worker.ps1`),
to the same ports of its own localhost: the forge addresses in the master's catalog then hold on both machines. NATS
asks nobody who they are, so whoever uses that machine can act as the master or any worker while the tunnel is up.

A worker with herdr sessions (`deploy/install-herdr-worker.ps1`) is no service, since herdr shows only the terminals of
its own account ([hc-runtime.md](hc-runtime.md)). Give it an account of its own without administrator rights: the
agent can read whatever that account can.

## Configuration

`NodeConfiguration` (in Messaging) adds the JSON file named by `AGENTSWARM_CONFIG` (the installer's settings outside
the program folder) after `appsettings.json`, below environment variables. The worker's `appsettings.json` holds
what an installed node needs; `dotnet run` uses the Development environment (`Properties/launchSettings.json`),
whose `appsettings.Development.json` starts the sidecar through `uv` from the source tree.

## Versions

`NodeVersion` (in Messaging) is the build's informational version, which a worker sends in
`RegisterRequest.Version` and the master keeps in `workers.version`. `deploy/publish.ps1` builds both nodes and
copies the sidecar's sources, stamped with the commit's version from GitVersion (`GitVersion.yml`: trunk-based, no
tags, every commit on master raises it by its Conventional Commits type; the tool is pinned in
`.config/dotnet-tools.json`); ordinary builds stay `1.0.0`.

## Install scripts

`deploy/install-master.ps1` and `deploy/install-worker.ps1` (helpers in `deploy/NodeSetup.ps1`, dot-sourced) need
administrator rights, so they are checked by hand on this machine, not by the tests. The worker's installer
rebuilds the sidecar's package in its environment on every run (`--reinstall-package`): uv keeps a built copy of an
unchanged version, new sources or not.
