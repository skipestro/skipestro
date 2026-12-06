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
- Registration is a core NATS request on `swarm.master.register`.
- Heartbeats are core publishes on `swarm.worker.<workerId>.hb` (`Worker:HeartbeatInterval`), which the master
  notes in `workers.last_seen_at`, ignoring workers it does not know, and shows a worker online for
  `Master:WorkerOfflineAfter`.

Subject tokens must match `Subjects.IsValidToken`. The correlation id of task messages is the task id.

## Protocol version

Nothing has been released yet, so messages and contracts change freely without raising `Protocol.Version`: master
and workers are always built and installed together.
