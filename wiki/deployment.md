---
title: Installed Nodes
---

## The master's service

`MasterApp` runs as the Windows service `Skipestro-Master` when started as one (content root then = its own folder);
it serves `GET /health` and `GET /version`.

The service runs as its own virtual account (`NT SERVICE\<name>`): no password to keep, and a profile of its own, which DPAPI needs for
the forge tokens ([architecture.md](architecture.md)). Its settings file only it and administrators can read; no secret goes into its environment, which
every user can read. NATS and the master listen on localhost only: neither has TLS, which SSH does for them on the way to other machines.

## Who may use the API

Localhost is no limit: a worker on the master's machine runs its agents there, as a user of its own. So the API and `/mcp` need a key (`ApiKey`), and
the rights on the folder it lies in are the whole of the authorization: Windows tells the users apart, and there is nothing to hand out or to keep.

- Every endpoint is closed unless it says `AllowAnonymous`. The installer asks `/health` and the command `/version` without a key.
- The master makes the key, but cannot let a person read it, as it does not know who that is: the installer is told.
- The key has a folder of its own, since the service must not write beside its settings, and a new file has to take on the rights of the old one.
- It keeps out other users, not programs of a person who may read it. And whoever takes the port while the master is off gets the key from
  the panel, which goes on asking: accepted, as only TLS would prevent it. A key that may be known is replaced by removing its file.
- The key would be worth little if the database could be read past it, and `ProgramData` lets every user read. So the installer closes the whole of
  `ProgramData\Skipestro`, and a folder in it is open only to whom it is granted. The person sees the names there and the keys in `Access`, nothing more.

## Who may do what in NATS

Every node has an NKey of its own, which it makes itself and whose private half never leaves its machine (`NatsKey`). The master alone decides who
gets in (`Nats/NatsAccess`): it writes the file the server's configuration includes, from the public halves in `tunnels`, and has the server read it
again. Without `Master:NatsAccess:File` nothing asks for keys, as in development; a worker shows its own all the same, so that keys can be handed out first
and asked for later.

- Only `skipestro worker add` hands a worker's key to the master, over SSH, where the machine has shown its host key. A worker cannot send
  it over NATS: anybody could.
- The swarm's streams are in the account of those who are not said to be in another. Naming an account for them would start anew with empty streams.
- The system account, which has the server read the file again, has a key of its own, so that no other connection can do so.
- The master writes the file again at every start, but NATS starts first. So the file lets the master in before it ever ran
  (`Skipestro.Master.exe nats-access`, run by the installer), and a key of the master that was removed takes the installer. Of NATS' folder the master may
  change only `access`: the rest of the server's settings is not its business.
- While the server reads the file again it refuses good keys too. Whoever connects has to try more than once.
- A worker may write only to subjects that name it, and read its own commands and the releases. A new subject or stream has to be
  added in `NatsAccess`, or the server drops it, which the sender hears nothing of but a timeout.
- An agent runs as its worker's user, so it can read that key and pass itself off as that worker, but as no other and not as the master.
- Whoever takes the port while NATS is off is believed to be NATS, which only TLS would prevent.

## A worker

A worker (`deploy/install-herdr-worker.ps1`) is no service, since herdr shows only the terminals of its own account
([hc-runtime.md](hc-runtime.md)). Give it an account of its own without administrator rights: the agent runs commands
as that account and can read whatever it can. winget may not work for such an account, so a repository's hooks install
through tools that do (`dotnet-install.ps1`, `uv`, `npm`) or from downloads.

The installer brings the worker alone: agents, Docker and whatever else a worker has are components, which Skipestro knows nothing
of but how to install them ([below](#equipping-a-worker)). `start.ps1` still holds a WSL distribution for workers set up before that, until
they are given the Docker component.

A worker on another machine reaches NATS and the forge through SSH ports the master's machine forwards, to the same
ports of its own localhost: the forge addresses in the master's catalog then hold on both machines.

## Tunnels

The master keeps these connections itself (`Tunnels/`), one `ssh` per tunnel.

- Tunnels are in the database, not in the settings, which only administrators can change and which take a restart. They
  are managed at `/tunnels`: whoever may use the API can have the localhost ports of the master's machine forwarded to a machine of their choice.
- The ports follow from `Master:NatsUrl` and the catalog's clone URLs, where they name localhost. Every tunnel gets all
  of them: a worker tells what it takes tasks on only once it is connected. `ports` of a tunnel adds others.
- A tunnel is named after its worker's id, by which the list of workers in Herdr puts the two together.
- The service's account sees no user's SSH files, so the master has a key of its own, in `tunnels` beside its database,
  made when first needed. The worker's machine lets it in for port forwarding and for one script, `control.ps1`, which is
  run whatever command comes and only starts, stops and updates the worker (`RemoteScripts.KeyOptions`).
- Nobody is there to be asked about an unknown machine, so a tunnel comes with the machine's host keys and accepts no
  other.
- A connection that breaks off without a word lives on in the worker's sshd, which by default never asks whether the other side is
  there. Windows lets the next tunnel listen on the same ports beside it, so `ExitOnForwardFailure` sees nothing wrong, but the worker's
  connections go to the dead one and time out. `ClientAliveInterval` in `sshd_config`, set by `deploy/setup-ssh-server.ps1`, ends it.
- `ssh` tells that the ports are forwarded only with `-v`, so the state is read from its debug lines.
- A worker on the master's own machine is reached at `localhost` and gets no connection: the ports would be taken.

## Setting up the catalog

`skipestro repository add` tries from the workers' machines whether they reach the repository, over the SSH of the person at the terminal as `worker add` does:
the master's own key there runs nothing but `control.ps1`. The check reads the worker's settings for its key and changes nothing. It warns only, as the key is
often let in on the forge after that. Where workers get tokens from the master the machines only try whether the forge answers: a token leaves the master for a worker
at a task and for nobody else, the CLI included.

## Starting and stopping workers

The master starts the workers it is told to run (`tunnels.runs`) and starts them again when they go offline
(`WorkerSupervisor`). Nothing on their machines does: a worker without the master has neither NATS nor the forge.

- It does so with `hc run` over SSH, as the worker's user. That starts herdr-core too if need be, without anyone signed in
  to Windows, and the terminal outlives the connection.
- Offline may only mean cut off, so the machine is asked first: `start` does nothing where the worker or its terminal
  (`skipestro-worker`) is there.
- A worker counts as staying only some time after its start (`Supervisor:StableAfter`): one that dies of the task it takes
  up again comes online each time. The count is kept in memory, so a restart of the master gives another round.
- A machine that cannot be reached is tried forever and counts as no start.
- A tunnel is saved before its worker is installed, so `runs` is off until the first start.
- A caller of the API that gives up does not cut the command short: Herdr gives up before a machine that sleeps has had its time.

## The `skipestro` command

`skipestro worker add` runs as the person whose Herdr shows the worker: that person's ssh already gets into the machine,
so it can hand over the master's key and the host keys, which the service could not do for itself. Its steps look at
what is there instead of keeping a record of what was done.

It refuses a user who is an administrator of the worker's machine: Windows' OpenSSH reads such a user's keys from another
file, and a worker should not have those rights anyway.

It is installed per person, in their profile, and `skipestro upgrade` replaces it there by the next version, which then does the rest: whatever else
is installed follows the version of the command. So an upgrade that was cut short goes on when it is run again.

- Windows lets nobody overwrite the files of a running program or rename their folder, but rename the files. So they are moved aside, and a later run removes them.
- The list of versions comes from the API of GitHub and is not signed. The release fetched is, and has to be of the version asked for.
- Whether pre-releases on GitHub count is part of the source's address (`#prereleases`). The next version of the command, the installer and the
  master are told an address and nothing else.
- Where the master looks is in its database (`PUT /update/source`), so that changing it takes neither an administrator nor a restart. Its settings
  (`Master:Releases:Source`) count only until it was told. Whoever has the key of the API can change it: all the master does with it is to tell of a
  newer version, and only of one that is signed.
- The command tells the master the source in use, at every upgrade again, as the master may not have answered before (`MasterSource`). A source named for
  one upgrade is not told: trying a build must not change where the panel looks. Of a folder the master is told that there is nowhere to look.
- GitHub answers 60 requests an hour without a token, for all programs behind one address. So looking for the newest version takes one request,
  and the master looks rarely (`Master:Releases:CheckInterval`).
- An older version is refused: `SchemaMigrator` would run it on a newer database without complaint. For the master `node_starts` tells it too, as a database may outlast its program.
- The command lies where the person's other programs can change it, before it is run as an administrator. Accepted: whoever is that person can wait for their consent anyway.

**What it prints** is the result in one short line, what the person has to do for it to work, an error with its remedy, and what a long wait
is for. No hints at what could be run next, no explanations of how it works, nothing about what was already in place: that is for `--help` and the
README. Warnings of lost data or of a security risk stay, however long. The install scripts keep to this too, as their output appears within the
command's.

## Published components

What workers can be equipped with is not part of Skipestro: whoever provides components puts them into the bucket
`skipestro-components` of NATS' object store. That is the whole contract with a provider, so none has to run while a worker is set up;
`skipestro components publish` is one, for a folder of components.

- NATS may let everybody in, and components are programs that run on every worker. So the index is signed
  and names each package by its hash, and the command takes only what is signed with a key the person trusts (`~/.skipestro/component-keys`).
  The key is not the one of releases: a provider need not be who builds Skipestro.
- An old index has a valid signature too. Nothing refuses one that was put back, but the list tells when it was published.
- Packages are not compressed and carry no times, since their hash is what tells a worker's component from a newer one.

## Equipping a worker

`skipestro worker apply` compares a person's description of the worker with what its machine has (`WorkerSetup`, `WorkerPlan`) and has
`worker-components.ps1` change it there over SSH, as the worker's user. The master is asked only to close and start the worker, and
knows no descriptions: what it schedules by is what the worker reports.

- What is installed is recorded on the worker's machine (`installed.json` in the component's folder), so any person's description can
  take over from another's.
- A component whose own check passes before its first installation was there before Skipestro. It is never uninstalled. The check runs before
  the worker is closed, as what it looks at may go down with the worker, such as Docker in WSL.
- The record is written before `install.ps1` runs, as pending: after a failure the next `apply` repeats the installation, and does not
  take the half of it for something that was there.
- A secret is only in the worker's settings. It travels in ssh's input, since a command line can be read by others, and neither the description,
  nor the component's scripts, nor `parameters.json` get it. Whether one is missing is told by the settings.
- The settings are changed only while the worker is closed and under `control.lock`, which keeps the master from starting it meanwhile.
- `run.ps1` needs a `start.ps1` that knows it, which comes with the worker's version, so an older worker is refused such a component.

## Configuration

`NodeConfiguration` (in Messaging) adds the JSON file named by `SKIPESTRO_CONFIG` (the installer's settings outside
the program folder) after `appsettings.json`, below environment variables. The worker's `appsettings.json` holds
what an installed node needs.

## Versions

`NodeVersion` (in Messaging) is the build's informational version, which a worker sends in `RegisterRequest.Version` and
the master keeps in `workers.version`. `deploy/publish.ps1` builds both nodes and the command, stamped with the commit's
version from GitVersion (`GitVersion.yml`: trunk-based, no tags, every commit on master raises it by its Conventional
Commits type; the tool is pinned in `.config/dotnet-tools.json`); ordinary builds stay `1.0.0`.

Whoever has a version takes no other build of it, neither `skipestro upgrade` nor a worker. So a build with uncommitted changes, which GitVersion
does not see, gets the time into its version (`deploy/BuildVersion.ps1`). On master that is a pre-release of the next patch, as one of the
present version would be older than it. A branch's pre-release of that same patch may then count as older than such a build, by the
alphabet: make these builds on a branch.

## Releases

The job `release` of the workflow on GitHub makes a signed pre-release of every commit on `master` (`deploy/release-github.ps1`). A public release is
the same one without that mark, so what was tried is what is published.

- Whoever has the signing key can put any program on the master's machine and the workers. So it is in the environment `release`, which GitHub gives
  to runs of `master` alone, and `master` takes changes only through pull requests. A secret of the repository would reach the workflow of any
  branch, agents' ones included.
- That job runs only what is merged. Never give the key or the right to write to a job that runs for pull requests.
- Tags are `release-<version>`: GitVersion takes `v<version>` and `<version>` for the source of versions, and one wrong tag would shift all
  that follow.
- CI leaves out the tests that need both Windows and Docker ([testing.md](testing.md)): run them before a release becomes a public one.
- GitHub may refuse a job's token to release a commit that changes `.github/workflows`. The release of the next commit has the same changes.
- An upgrade may be cut off or find a wrong file. Keep that `MasterInstallation` fetches and unpacks all before it stops the master.

## Updates of workers

A worker follows the master: the version it is to run is always the master's own, whose build brings the worker's along
(`release/` in its program folder). The master hands it to NATS' object store, which reaches a worker's machine through the
tunnel it has anyway, and changes the workers it runs (`tunnels.runs`) by commands over SSH (`Updates/`, `control.ps1`). It
does not take the worker's help, so one that is off, broken or refused for its protocol can be changed too.

Where a change stands is in `worker_updates` alone; nothing on the worker's machine decides or remembers it. A step is
written before it is taken, and every command can be repeated, so the master goes on from the row after a restart.

- `Preparing`: the worker works on. Its present version fetches the new one and has it check itself on a copy of the
  database (`Preparation`, `SelfCheck`). A check must not do any of the worker's work: it would take commands from the
  running worker, send its messages twice and close its session's terminal. So it asks the master on `Subjects.Check`, not by
  registering. The argument `check` and its exit code stay as they are, since an older version runs it.
- `Draining`: no more tasks, and the switch begins once the worker has none. Commands of a person (continue, send back)
  still go out; they wait in the stream for the new version.
- `Switching`: closed, database copied to `backup/<version>`, started as the new version. The row goes when that registers.
- `worker_updates.switched` holds the old version back from then on. An older worker would run on a newer database
  without complaint, as `SchemaMigrator` ignores migrations it does not know. So there is no way back by itself: after a
  failure the worker stays off until a person tries again or the master has another version. Going back by hand means
  putting the copy back, and loses what the new version did since.
- A failed change is not tried again by itself; a machine or NATS out of reach is no failure and is.
- NATS may let everybody in, so a worker takes only what is signed with the key its own build
  has embedded (`release-key.pub.pem`), and nothing older than itself. A build without the key updates nothing. Keep the
  object names and the manifest readable to workers of any age.
- `start.ps1` and `control.ps1` come with each version and replace the installed ones when it is started.
- NATS' client waits forever for the list of an empty object store.

## Upgrades of the master

`skipestro upgrade` and `skipestro master install` start the command anew as an administrator (`Masters/`), which fetches the release itself, checks its signature into a
folder only administrators write to, and runs `install-master.ps1`, which is within the command: script and master are always of one version. The master
only tells of newer versions. Whoever got hold of it could otherwise replace programs of the machine.

- The administrator may be somebody else than the person at the terminal, so that person's name goes along: the key is for them.
- What that process tells comes through a pipe. A file would have an administrator write where the person says.
- It goes on when the terminal is closed or Ctrl+C pressed, as half-way there may be no master.
- Going back is safe only while the new version has done nothing but change the database: later it may have sent messages and
  opened pull requests the copy of the database knows nothing of. The master notes in `node_starts` that it got past the
  migrations, before anything else of it starts (`MasterApp.NoteStartAsync`); `MasterInstallation` reads that. Whatever acts on the
  world must therefore start after it.
- The program and the database go back, but not what the script changed of NATS, the services and the rights. The script must leave these so that the last version runs with them.
- Windows starts a crashed service again after some seconds, also in the middle of going back, so the service is disabled
  for that time.

## Restore points

`skipestro upgrade --restore-point` keeps the whole swarm, `skipestro rollback` brings it back (`RestorePoints/`, `Masters/MasterRestore.cs`). Master and workers
number their messages for each other, so a database that goes back alone would have new messages taken for old ones. Hence all or nobody: both refuse before
they change anything if one worker cannot go along.

- A message sent by the one side and not yet taken by the other would be in neither database. So the workers are closed, then the master, and only then NATS is asked
  whether all was taken. What still lies in an outbox is in the database and is sent again.
- Going back deletes the streams instead of emptying them: an emptied one remembers the ids of the last ten minutes, and would drop what the old outboxes send again.
- The workers are reached by the SSH of the person, not by the master's key: that way works with a master that does not start, and `control.ps1` is of whatever version the worker has.
- The restore point's own copy of the command does the rollback, since it knows what it kept, and its embedded script sets up NATS, services and rights as that version wants them. So
  only a version that has `rollback` can be gone back to.
- The master's part is in `ProgramData`, not with the person's: what runs as a service must not lie where the person's programs can change it.
- How far a rollback has come is in the person's `point.json`. Every step can be repeated, and until the last is done `upgrade` refuses.
- The workers are closed through the master where it answers, which also takes `runs` from them: its supervisor would start them again in the middle.
- A worker with a task holds up a rollback too: its session outlives the closed worker, and would work on with no database knowing of it.

## Install scripts

`deploy/install-master.ps1` (helpers in `deploy/NodeSetup.ps1`, dot-sourced) and `deploy/install-prerequisites.ps1` need
administrator rights, so they are checked by hand, not by the tests. So is Windows' question for these rights.
