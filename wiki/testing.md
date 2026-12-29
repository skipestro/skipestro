---
title: Testing
---

## What the tests start

No test calls a model. Messaging and the full-cycle tests start a `nats:2.11` container via
Testcontainers; the tests against a real Forgejo start `codeberg.org/forgejo/forgejo:<version>-rootless` (pinned in
`ForgejoServer`), whose pull requests update asynchronously after a push — wait for them rather than asserting at
once.

## Tests against real forges

`Skipestro.Forges.IntegrationTests` is built with the solution, but neither `dotnet test --solution` nor CI runs it: its tests are slow and
matter only to what talks to a forge. Run the group of a forge (`-trait Forge=<name>`) after a change to its adapter, and every group after
one to the contracts in `Skipestro.Forges`, `ForgeObserver` or `ForgePublisher`; nothing else tells that a real forge no longer works.

The project is no Microsoft.Testing.Platform application, which is what leaves it out, so `dotnet test` cannot run it: use `dotnet run`,
with the options of xUnit's own runner after `--`. A group that does not exist runs no test and still succeeds.

Those of GitHub go to github.com, in the repository `TestRepo` the bot may write to: a GitHub App (`SKIPESTRO_GITHUB_APP_ID`, and the file of its private key in
`SKIPESTRO_GITHUB_APP_KEY_FILE`), else the user whose token is in `SKIPESTRO_GITHUB_TOKEN`. Without either they are skipped, which is no failure. They leave closed issues and pull requests behind, which GitHub lets nobody delete.

## Linux in CI, Windows here

CI runs the tests on Linux, on pull requests and on `master`. What only
Windows can do is skipped there with `Assert.SkipUnless` and its reason: the batch files standing in for workers and
`hc`, the worker's `.exe`, folders kept by an open file. On GitHub it runs them on Windows too, but without those that need
Docker, which starts no Linux containers there: a test that starts one carries `[Trait("Needs", "Docker")]`. What needs both, such as
`PreparationTests`, runs in neither, so run the whole suite on a Windows machine with Docker as well. An agent on a worker has fewer rights there than a person: it came by SSH with a key, so Windows lets it neither write to
the event log nor use DPAPI.

Test processes may share the machine with a whole suite: a time limit in a test has to leave room for PowerShell to start.

## Shared helpers and internals

Test helpers shared across projects (`tests/Shared/*`, `TestDatabase.cs`, `NatsServer.cs`) are linked with
`<Compile Include>`, not referenced; internals are exposed to test projects through `InternalsVisibleTo`.

## Test hosts

Hosts built in tests clear configuration sources first, because both nodes' `appsettings.json` get copied into the
test output.

## NATS that asks for keys

`NatsAccessTests` has the server in a container, which does not see the file the master writes: the test copies it in and has the master
reload the server again.

## The fake ssh

`tests/Skipestro.FakeSsh` stands in for `ssh` and `ssh-keygen`; the host in the tunnel's target picks how a connection
goes, and a file beside the key how a command is answered.

## The scripts on a worker's machine

`StartScriptTests` and `ControlScriptTests` run the real `start.ps1` and `control.ps1` with batch files in place of workers
and of `hc`. What sshd makes of the key's options is checked by hand only.

## The fake herdr-core

`tests/Skipestro.FakeHc` stands in for `hc connect`: one terminal whose session (`FAKE_HC_MODE`) runs the hooks it
was given, through the real `Skipestro.Worker hook`, and in mode `work`, which the full-cycle tests use, commits a file.
