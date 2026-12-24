---
title: Testing
---

## What the tests start

No test calls the Claude API. Messaging and the full-cycle tests start a `nats:2.11` container via
Testcontainers; the Forgejo tests start `codeberg.org/forgejo/forgejo:<version>-rootless` (pinned in
`ForgejoServer`), whose pull requests update asynchronously after a push — wait for them rather than asserting at
once.

## Shared helpers and internals

Test helpers shared across projects (`tests/Shared/*`, `TestDatabase.cs`, `NatsServer.cs`) are linked with
`<Compile Include>`, not referenced; internals are exposed to test projects through `InternalsVisibleTo`.

## Test hosts

Hosts built in tests clear configuration sources first, because both nodes' `appsettings.json` get copied into the
test output.

## The fake sidecar

`tests/AgentSwarm.FakeSidecar` implements the [sidecar protocol](sidecar.md) (`FAKE_SIDECAR_MODE`: success,
questions, error, crash, hang, nameless; given `unnamed_branches`, success and questions first propose
`fake/<repository>`) and is what worker and integration tests run.

## The fake herdr-core

`tests/AgentSwarm.FakeHc` stands in for `hc connect`: one terminal whose session (`FAKE_HC_MODE`) only runs the hooks it
was given, through the real `AgentSwarm.Worker hook`.
