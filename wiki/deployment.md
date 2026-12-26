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

A worker on another machine reaches NATS and the forge through SSH ports the master's machine forwards, to the same
ports of its own localhost: the forge addresses in the master's catalog then hold on both machines. NATS asks nobody
who they are, so whoever uses that machine can act as the master or any worker while the tunnel is up.

## Tunnels

The master keeps these connections itself (`Tunnels/`), one `ssh` per tunnel.

- Tunnels are in the database, not in the settings, which only administrators can change and which take a restart. They
  are managed at `/tunnels`; like the whole API it asks nobody who they are, so any program on the master's machine can
  have its localhost ports forwarded to a machine of its choice.
- The ports follow from `Master:NatsUrl` and the catalog's clone URLs, where they name localhost. Every tunnel gets all
  of them: a worker tells which repositories it serves only once it is connected. `ports` of a tunnel adds others.
- A tunnel is named after its worker's id, by which the dashboard puts the two together.
- The service's account sees no user's SSH files, so the master has a key of its own, in `tunnels` beside its database,
  made when first needed. The worker's machine lets it in for port forwarding and for one script, `control.ps1`, which is
  run whatever command comes and only starts and stops the worker (`RemoteScripts.KeyOptions`).
- Nobody is there to be asked about an unknown machine, so a tunnel comes with the machine's host keys and accepts no
  other.
- `ssh` tells that the ports are forwarded only with `-v`, so the state is read from its debug lines.
- A worker on the master's own machine is reached at `localhost` and gets no connection: the ports would be taken.

## Starting and stopping workers

The master starts the workers it is told to run (`tunnels.runs`) and starts them again when they go offline
(`WorkerSupervisor`). Nothing on their machines does: a worker without the master has neither NATS nor the forge.

- It does so with `hc run` over SSH, as the worker's user. That starts herdr-core too if need be, without anyone signed in
  to Windows, and the terminal outlives the connection.
- Offline may only mean cut off, so the machine is asked first: `start` does nothing where the worker or its terminal
  (`agentswarm-worker`) is there.
- A worker counts as staying only some time after its start (`Supervisor:StableAfter`): one that dies of the task it takes
  up again comes online each time. The count is kept in memory, so a restart of the master gives another round.
- A machine that cannot be reached is tried forever and counts as no start.
- A tunnel is saved before its worker is installed, so `runs` is off until the first start.

## The `agentswarm` command

`agentswarm worker add` runs as the person whose Herdr shows the worker: that person's ssh already gets into the machine,
so it can hand over the master's key and the host keys, which the service could not do for itself. Its steps look at
what is there instead of keeping a record of what was done.

It refuses a user who is an administrator of the worker's machine: Windows' OpenSSH reads such a user's keys from another
file, and a worker should not have those rights anyway.

## Configuration

`NodeConfiguration` (in Messaging) adds the JSON file named by `AGENTSWARM_CONFIG` (the installer's settings outside
the program folder) after `appsettings.json`, below environment variables. The worker's `appsettings.json` holds
what an installed node needs.

## Versions

`NodeVersion` (in Messaging) is the build's informational version, which a worker sends in `RegisterRequest.Version` and
the master keeps in `workers.version`. `deploy/publish.ps1` builds both nodes and the command, stamped with the commit's
version from GitVersion (`GitVersion.yml`: trunk-based, no tags, every commit on master raises it by its Conventional
Commits type; the tool is pinned in `.config/dotnet-tools.json`); ordinary builds stay `1.0.0`.

## Updates of workers

A worker follows the master: the version it is to run is always the master's own, whose build brings the worker's along
(`release/` in its program folder). The master hands it to NATS' object store, which reaches a worker through the tunnel it
has anyway, and the worker fetches it. So one that was off catches up when it starts, and the master needs no right to run
anything on its machine.

- Neither NATS nor the API asks anybody who they are, so a worker takes only what is signed with the key its own build
  has embedded (`release-key.pub.pem`), and nothing older than itself. A build without the key updates nothing.
- The question on `Subjects.Update` stands apart from the registration and from `Protocol.Version`: a worker refused for
  its protocol must still learn what to change to. Only add optional members to its records, and keep the object names and
  the manifest readable to workers of any age. A refused worker stays up, without tasks, for the same reason.
- All workers change at once, each after its running task, and go back on their own if it fails. A version that failed is
  not tried again until a person asks or the master has another one.
- `start.ps1` supervises: a version on trial has to be taken in by the master, before which it takes no commands and no
  tasks. So going back may restore the database from before the trial without losing anything. Once `accepted` is written
  there is no way back but by hand.
- `start.ps1` comes with each version and replaces the installed one after a trial, for the next start. Nothing goes back
  from a broken one by itself, and an older one starts newer workers: keep the files they share (`Launcher`) compatible.
- NATS' client waits forever for the list of an empty object store.

## Install scripts

`deploy/install-master.ps1` (helpers in `deploy/NodeSetup.ps1`, dot-sourced) and `deploy/install-prerequisites.ps1` need
administrator rights, so they are checked by hand, not by the tests.
