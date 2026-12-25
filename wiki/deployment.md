---
title: Installed Nodes
---

## The master's service

`MasterApp` runs as the Windows service `AgentSwarm-Master` when started as one (content root then = its own folder);
it serves `GET /health` and `GET /version`.

The service runs as its own virtual account (`NT SERVICE\<name>`): no password to keep. The forge tokens go into the
settings file, which only the service and administrators can read, never into the service's environment, which every
user can read. NATS and the master listen on localhost only until NATS has TLS and per-worker NKeys.

## A worker

A worker (`deploy/install-herdr-worker.ps1`) is no service, since herdr shows only the terminals of its own account
([hc-runtime.md](hc-runtime.md)). Give it an account of its own without administrator rights: the agent runs commands
as that account and can read whatever it can. winget may not work for such an account, so a repository's hooks install
through tools that do (`dotnet-install.ps1`, `uv`, `npm`) or from downloads.

Docker for a worker (`-Docker`) is an engine in the user's own WSL distribution rather than Docker Desktop, which runs
only while its user is signed in to the desktop and lets nobody else in. An administrator's script cannot set it up:
distributions belong to a user. WSL counts only processes started from Windows, not systemd's services, so `start.ps1`
holds one in the distribution for as long as the worker runs. WSL needs mirrored networking: the port forwarding of its
default mode drops a connection once the client closes its side, which loses the output of `docker run` and `docker
exec`.

A worker on another machine reaches NATS and the forge through SSH ports the master's machine forwards
(`deploy/connect-worker.ps1`), to the same ports of its own localhost: the forge addresses in the master's catalog then
hold on both machines. NATS asks nobody who they are, so whoever uses that machine can act as the master or any worker
while the tunnel is up.

## Configuration

`NodeConfiguration` (in Messaging) adds the JSON file named by `AGENTSWARM_CONFIG` (the installer's settings outside
the program folder) after `appsettings.json`, below environment variables. The worker's `appsettings.json` holds
what an installed node needs; `dotnet run` uses the Development environment (`Properties/launchSettings.json`),
whose `appsettings.Development.json` starts the sidecar through `uv` from the source tree.

## Versions

`NodeVersion` (in Messaging) is the build's informational version, which a worker sends in `RegisterRequest.Version` and
the master keeps in `workers.version`. `deploy/publish.ps1` builds both nodes, stamped with the commit's version from
GitVersion (`GitVersion.yml`: trunk-based, no tags, every commit on master raises it by its Conventional Commits type;
the tool is pinned in `.config/dotnet-tools.json`); ordinary builds stay `1.0.0`.

## Install scripts

`deploy/install-master.ps1` (helpers in `deploy/NodeSetup.ps1`, dot-sourced) and `deploy/install-prerequisites.ps1` need
administrator rights, so they are checked by hand, not by the tests.

No installer brings the [sidecar](sidecar.md): it runs from the source tree, for development and the tests.
