---
title: The Projects Panel, the Workers and the Overview in Herdr
---

`herdr/mods/projects` is a mod of the Herdr app: a flat list of the person's projects, the workspaces of each and the
sessions open in them. A session is a person's own Claude Code in a tab, not a task: the master learns of nothing until
the session creates a task through [MCP](mcp.md).

- `projects.json` lies in the app's folder, not in the master's catalog: it holds folders of one machine, and a
  project need not be known to the master. `workspace`, `repository` and `members` name the catalog's entries: the overview maps
  tasks to projects by them, and a session's skills read them.
- A folder with `workspace` is that of tasks on that workspace of the master, one with `repository` alone that of tasks on the
  repository. Without a `workspace` a task goes by its root, so of two workspaces with one root each has to name its own.
- A workspace's space is found by its name (`<project> / <workspace>`), as `space.new` gives a mod no id. Renaming the
  space in Herdr therefore detaches it, and the next click opens a new one.
- A tab's name comes from the terminal title, which Claude Code sets itself after the first message, so the agent is asked
  for nothing. Only a tab still called `New session (n)` is renamed, and once: a name a person gave stays.
- The same mod names the spaces and tabs of the workers' sessions ([hc-runtime.md](hc-runtime.md)), on every machine
  Herdr is connected to: a worker only labels its terminals, and names are kept by the app, not by herdr-core. Without
  the mod they are called after the working copy's folder.
- Herdr overwrites its own layouts at every start and docks no mod into them, so the installer puts the panel into a
  copy named `projects`. That copy misses Herdr's later changes to `main`; delete it and install again to take them over.

## The workers

The last list of the side bar, the same mod with `props: { view: "workers" }`. The installer adds it to a layout that lacks it,
so one taken out by hand comes back with the next installation.

- It joins `GET /workers` with `GET /tunnels`: only a worker whose machine the master knows can be started and stopped, and
  such a machine is listed even before its worker has registered.
- The master updates workers by itself but never tries a failed update again, so only then the menu has "Update", and the
  version is marked. A worker closed for the update has no "Start", as starting it is that very try.
- Herdr draws only files of its own folder, so the icons that components bring are kept there in `agentswarm-icons`, named by their hash and
  beside `mods`: any file saved within `mods` starts the mod anew. Herdr draws them in one color, which is what tells a component that
  cannot be used.
- The menu is a popup, a copy of the mod that ends when it closes, while a machine may take over a minute to answer. So the
  menu only leaves the choice in a shared value, and the list sends it to the master and shows the outcome. Shared values
  outlive a restart, hence the list ignores a choice from before it was there.

## The overview

In Herdr it is called "AgentSwarm Dashboard"; here and in the code it is the overview.

A tab with a board of the master's tasks; sessions are left to the side panels. It is the same mod, opened with
`props: { view: "overview" }`, since a mod cannot import another one's files; its dialogs and the tabs with
a task's changes are copies of it too.

- It asks the master's `GET /board` every few seconds, hence a request of its own without descriptions and logs
  (`TaskBoard`). The address and the path of the API's key are fixed to those of an installed master: the board is for the person at the master's machine.
- The list above the board has the tasks that go nowhere without a person, of all projects whatever the filter: the
  filter narrows the board, not what waits for the person. Reviews come last, as they take long and hold up nothing,
  while an agent that waits holds its worker. An agent
  asking in its terminal leaves its task `Running`; the master tells it by the last message in the task's log, whose
  wording the worker and the master share as `TerminalWait`.
- The master's version and the button to update it are here, since the master cannot tell of itself while it is replaced.
  The overview takes an update for under way as long as the master is away after one was asked for, up to five minutes.
- The mod is not part of the master's update, as it lies in the app's folder of a person whom the updater does not know.
  `agentswarm dashboard install` writes a hash of its files to `revision.txt`, the master's build makes the same (`HerdrMod`), and the
  overview offers to run the command when they differ. It does not do so by itself, as Herdr then starts all copies of the mod anew and text not
  sent yet is lost: the person knows when that does no harm. The command brings the mod along and is itself updated with the master, so the mod needs nobody's rights
  but the person's: neither the master nor the updater may write to that folder, which any program of the person can turn into a link
  to elsewhere.
- A card finds its terminal by the label `herdr.tab`, the name of the working copy's folder, which is the task's id. A
  terminal lives only as long as a turn, so at other times the card opens the pull request or the issue, and
  without either nothing: a task's log is for an agent to read ([mcp.md](mcp.md)).
- The steps with a task are where its reason is: for one that waits in the list, for others on the card, never on both.
  While a worker has not confirmed a stop the master refuses the next step, so the board tells it (`stopping`) and none is offered.
- "Write spec" starts a session with `/orchestrate <task id>` in the folder of what the task is on. Its
  tab carries the task's title and is found again by it, so renaming either makes the button start a second session.
- A task in review is decided on in the tab with its changes, not in the list, so that nothing is merged unseen. The
  changes come from the person's own clone, not from the master, which has none, or the worker, which may be off: a
  repository without a workspace in `projects.json` has no diff.
- A task that changed nothing has a tab with its report instead, with the same decisions.
- Without a pull request accepting merges nothing, so the button there says that the branch is kept.
- Comments on a diff's lines are kept in Herdr's shared values, as its `localStorage` is apart for each tab and dialog, and are never put on the lines of a pull request. Each
  has its commit and the lines themselves: after another push the numbers may mean other lines, so such a comment is
  shown with its own lines above the diff. They are dropped once the task has ended.
