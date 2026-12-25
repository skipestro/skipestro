# Wiki Index

> **Rules:**
>
> **Reading.** Before planning or implementing a change, read every wiki page relevant to the affected area —
> when in doubt, read it. Check the wiki before spawning an agent to explore the codebase.
>
> **Writing.** The default is **do not add**. One question decides it: *would someone make a wrong decision
> without this?* If no, leave it out — an extra paragraph is a cost, not a contribution.
>
> - Write down only what the code cannot state: design decisions and why they were made, implicit contracts,
>   non-obvious constraints, and traps you have to know *before* writing code.
> - Never restate what the code, types, signatures or tests already say. It adds noise and rots out of sync.
> - **The wiki describes the current state, not the history.** No changelogs, no "used to be", no migration
>   narratives. Git carries that. If a past mistake is what makes today's rule non-obvious, keep the reason in
>   one sentence and drop the story.
> - Having explored the codebase is not by itself a reason to write anything down. Record a finding only if it
>   clears the bar above.
> - **After a change, fix what it made wrong.** Correct or delete the stale text in place — never append a note
>   about what changed.

- [build-run.md](build-run.md) — build and test platform, analyzers as errors, central package versions, the
  machine's old git
- [testing.md](testing.md) — containers the tests start, helpers shared across test projects, test hosts, the
  fake sidecar
- [architecture.md](architecture.md) — projects and their dependencies, SQLite schemas and migrations,
  configuration binding
- [messaging.md](messaging.md) — the outbox/inbox invariant, streams and subjects, registration and
  heartbeats, the protocol version
- [tasks.md](tasks.md) — a task on the master: working copy from the catalog, scheduling, applying worker
  events, the task log, stop/continue/requeue/cancel, retry, deletion
- [branch-names.md](branch-names.md) — task branches: named from a template once for every run, left unnamed
  for a reason, named by a person from the agent's proposals, moved to on the worker
- [questions.md](questions.md) — an agent asking a person: the `ask_person` tool, rounds of questions,
  answers sent back to the same session
- [usage.md](usage.md) — tokens and cost: final counts per model response, `message_usage`, pricing, the
  usage page
- [worker.md](worker.md) — running a task on a worker: working copies, provisioning hooks, the session's
  turns, pushing, releasing
- [sidecar.md](sidecar.md) — the Python sidecar's JSON-line protocol, cancellation, the agent's system prompt
  and settings
- [hc-runtime.md](hc-runtime.md) — sessions as Claude Code in herdr terminals (`hc`) instead of the sidecar: hooks,
  startup dialogs, what is missing
- [herdr-panel.md](herdr-panel.md) — the panel of projects, workspaces and sessions in the Herdr app, and the
  overview with the task board
- [forge.md](forge.md) — Forgejo: issues imported as tasks, pull requests, reviews, issue comments
- [web-ui.md](web-ui.md) — the Blazor UI on Fluent UI: layout, live pages, dashboard, task pages
- [mcp.md](mcp.md) — the `/mcp` server for agents such as Claude Code, `wait_for_task`
- [deployment.md](deployment.md) — the master's service, workers on other machines, node configuration, versions from
  GitVersion, publish and install scripts

Work still to do is in the Forgejo issues; ideas not yet decided are on the
[Roadmap](http://localhost:3300/Its-my-diy/AgentSwarm/wiki/Roadmap) page of the Forgejo wiki.
