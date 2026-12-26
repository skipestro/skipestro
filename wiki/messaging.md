---
title: Messaging
---

## Reliable messaging — the core invariant

Every state change and the messages it causes are written in one SQLite transaction: the handler gets the
`IDbTransaction` and calls `Outbox.EnqueueAsync`; `OutboxRelay` publishes later with `Nats-Msg-Id` = message id
(JetStream dedup window 10 min). Incoming envelopes go through `InboxProcessor.ProcessAsync`: dedup by message id,
then ordering by a per-(sender, correlation) `seq` cursor; out-of-order messages are NAKed for redelivery. The
message is acked only after the transaction commits. Never publish to NATS directly from business code, and never
ack before the commit.

## Topology

`Subjects`, `StreamTopology`:

- Stream `COMMANDS` (`swarm.worker.<workerId>.cmd`, work queue, one durable consumer per worker) carries
  master→worker commands.
- Stream `EVENTS` (`swarm.evt.<workerId>.<taskId>`) carries worker→master events to the `master` consumer.
- Registration is a core NATS request on `swarm.master.register`, sent at start-up and again each time the worker's
  NATS connection is restored. It lists the tasks the worker holds a row for, each with its assignment number, and
  the master reconciles that list with its own records ([tasks.md](tasks.md)).
- Heartbeats are core publishes on `swarm.worker.<workerId>.hb` (`Worker:HeartbeatInterval`), which the master
  notes in `workers.last_seen_at`, ignoring workers it does not know, and shows a worker online for
  `Master:WorkerOfflineAfter`.

Subject tokens must match `Subjects.IsValidToken`. The correlation id of task messages is the task id. Every subject
a worker writes to starts with its own id, so that per-worker NKey permissions can be written as prefixes; a subject
keyed by the task alone would let any worker publish events for any task.

## Why NATS and not Temporal

Temporal was considered as the backbone and dropped. Assignments are persistent and re-planned by a person, so its
activity heartbeats and timeouts add nothing; it would move the source of truth for task state out of SQLite and add
a server with its own database; and its workflow history limits cannot carry the agent's progress stream, which
would need NATS anyway.

## Protocol version

Raise `Protocol.Version` with a change that master and worker must make together: workers change their
version after the master ([deployment.md](deployment.md)), which refuses the registration of one that speaks another version
and gives it no tasks. Commands can still reach a worker whose connection outlived the master's change: it leaves the first
of another version, and all after it, in the stream until it is accepted again. A command must therefore not be held back
on the master while a worker changes its version; one held back would also stop the later ones of its task, which are
applied in order.
