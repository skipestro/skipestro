---
title: MCP Server
---

`Mcp/SwarmTools.cs`. `/mcp` serves the same operations as the API to an agent such as Claude Code over Streamable
HTTP, stateless, with the API's key ([deployment.md](deployment.md)) (`Master:Mcp:Enabled`, on by default):

- `list_tasks`, `get_task` (with the last run's report), `get_task_run` (the report of an earlier one), `get_task_log` (paged by event id);
- `create_task` (through `TaskCreation`, as `POST /tasks`), `import_issue` (through `IssueImport`, as `POST /tasks/import`, [forge.md](forge.md)), `queue_draft` ([tasks.md](tasks.md));
- `control_task` (stop, continue, requeue, cancel, retry, delete);
- `accept_task`, `send_back_task`, `decline_task` (through `TaskReview`, [forge.md](forge.md)); tools of their own
  rather than actions of `control_task`, because a client asks for permission per tool, and accepting and declining
  are a person's decisions while sending back is not;
- `list_repositories`, by which a session in a local clone finds the catalog's name for it;
- `list_workers`;
- `wait_for_task`, which polls the task every `Master:Mcp:WaitPollInterval` until it reaches one of the given
  states (then with the last run's report) or its timeout (at most 10 minutes, so a client's own call timeout is not hit; the caller calls again),
  reporting progress meanwhile, and returns it with the log events after the caller's cursor.

The text of an issue may be anybody's, and an agent that reads it here has the rights of the person it works for. So a draft of an issue comes with
`TaskView.Warning`; a tool that gives out more of what strangers wrote, such as comments, needs the like. It only makes an injection less likely to
work: what holds is that a person approves the spec and accepts the result.

A refusal is an `McpException` carrying the API's reason.

It is registered for interactive sessions in user scope outside this repository, never in a committed `.mcp.json`,
which Skipestro's own agents would load.
