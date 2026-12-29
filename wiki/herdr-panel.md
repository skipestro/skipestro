---
title: The Projects Panel, the Workers and the Overview in Herdr
---

`herdr/mods/projects` is a mod of the Herdr app: a flat list of the catalog's projects, the places of each (its workspaces and
repositories) and the sessions open on them. A session is a person's own Claude Code in a tab, not a task: the master learns of nothing until
the session creates a task through [MCP](mcp.md).

- The projects are the master's, the folders are not: a folder is one of this computer, where only the person's own sessions need it. It is
  kept in Herdr's shared values by the place, not by the project, so a place in two projects has one.
- The list last told is kept there too, so that sessions can be opened while the master is away.
- A place's space is found by its name (`<project> / <place>`), as `space.new` gives a mod no id. Renaming the
  space in Herdr, or the project, therefore detaches it, and the next click opens a new one.
- A tab's name comes from the terminal title, which Claude Code sets itself after the first message, so the agent is asked
  for nothing. Only a tab still called `New session (n)` is renamed, and once: a name a person gave stays.
- The same mod names the spaces and tabs of the workers' sessions ([hc-runtime.md](hc-runtime.md)), on every machine
  Herdr is connected to: a worker only labels its terminals, and names are kept by the app, not by herdr-core. Without
  the mod they are called after the working copy's folder.
- Herdr overwrites its own layouts at every start and docks no mod into them, so the installer puts the panel into a
  copy named `projects`. That copy misses Herdr's later changes to `main`; delete it and install again to take them over.

## The dialog of a project

- What repository a folder is of is worked out by the master (`RepositoryLookup`), where it can be tested; the panel only asks git for `origin`.
- The person's own address stands in the field, not the forge's: which of them the workers get at, only the person knows.
- The panel takes secrets out of an address before it sends it, as it goes in a query.
- Repositories are saved first, each a request of its own. One that is saved turns into a choice in the dialog at once, so that saving again after
  a failure neither refuses nor repeats it.
- The workers try a repository only once it is saved: `skipestro repository check` goes by its name, and its answer is a warning all the same.
- A project's name cannot be changed, since its spaces are found by it.

## The workers

The last list of the side bar, the same mod with `props: { view: "workers" }`. The installer adds it to a layout that lacks it,
so one taken out by hand comes back with the next installation.

- It joins `GET /workers` with `GET /tunnels`: only a worker whose machine the master knows can be started and stopped, and
  such a machine is listed even before its worker has registered.
- The master updates workers by itself but never tries a failed update again, so only then the menu has "Update", and the
  version is marked. A worker closed for the update has no "Start", as starting it is that very try.
- Herdr draws only files of its own folder, so the icons that components bring are kept there in `skipestro-icons`, named by their hash and
  beside `mods`: any file saved within `mods` starts the mod anew. Herdr draws them in one color, which is what tells a component that
  cannot be used.
- A menu is a popup, a copy of the mod that ends when it closes, while a machine may take over a minute to answer. So it
  only leaves the choice in a shared value, and the list sends it to the master and shows the outcome.

## The overview

In Herdr it is called "Skipestro Dashboard"; here and in the code it is the overview.

A tab with a board of the master's tasks; sessions are left to the side panels. It is the same mod, opened with
`props: { view: "overview" }`, since a mod cannot import another one's files; its dialogs and the tabs with
a task's changes, report or conversation are copies of it too.

- It asks the master's `GET /board` every few seconds, hence a request of its own without descriptions and logs
  (`TaskBoard`). The address and the path of the API's key are fixed to those of an installed master: the board is for the person at the master's machine.
- The list above the board has the tasks that go nowhere without a person, of all projects whatever the filter: the
  filter narrows the board, not what waits for the person. Reviews come last, as they take long and hold up nothing,
  while an agent that waits holds its worker. An agent
  asking in its terminal leaves its task `Running`; the master tells it by the last message in the task's log, whose
  wording the worker and the master share as `TerminalWait`.
- The master's version and a newer one there is are here, but no button to upgrade: that takes an administrator, and its progress and errors belong
  in a terminal.
- The mod lies in the app's folder of a person. `skipestro dashboard install` writes a hash of its files to `revision.txt`, the master's build
  makes the same (`HerdrMod`), and the overview tells when they differ: `skipestro upgrade` brings both to one version, but only for the person who runs it.
  Neither the master nor an administrator's process may write to that folder, which any program of the person can turn into a link to elsewhere.
- A click on a card opens the conversation with the agent, which there is in every state but a draft's, and which leads to all else of the task.
- A task finds its terminal by the label `herdr.tab`, the name of the working copy's folder, which is the task's id. A terminal lives only as long
  as a turn, so at other times nothing leads to it.
- The steps with a task are where its reason is: for one that waits in the list, for others on the card, never on both. The conversation has them too.
  While a worker has not confirmed a stop the master refuses the next step, so the board tells it (`stopping`) and none is offered.
- "Write spec" starts a session with `/orchestrate <task id>` in the folder of what the task is on. Its
  tab carries the task's title and is found again by it, so renaming either makes the button start a second session.
- A task in review is decided on in the tab with its changes or that of its conversation, not in the list, so that nothing is merged unseen. The
  changes come from the master ([forge.md](forge.md#the-masters-own-clones)), so that whoever may ask it needs neither a clone nor
  access to the forge, and not from the worker, which may be off.
- A task that changed nothing has a tab with its report instead, with the same decisions.
- Without a pull request accepting merges nothing, so the button there says that the branch is kept.
- Comments on a diff's lines are kept in Herdr's shared values, as its `localStorage` is apart for each tab and dialog, and are never put on the lines of a pull request. Each
  has its commit and the lines themselves: after another push the numbers may mean other lines, so such a comment is
  shown with its own lines above the diff. They are dropped once the task has ended.

## The conversation

The tab a card opens shows `GET /tasks/{id}/chat` ([tasks.md](tasks.md)) and the comments on its pull requests ([forge.md](forge.md)).

- Herdr's `fetch` gives a mod only whole answers and its `WebSocket` sends no key, so nothing can be streamed to the tab: it asks twice a second while the agent
  works and the tab is in sight, else every few seconds. The forges are asked twice a minute, and only in sight, since GitHub limits requests.
- A message to an agent that is not at work sets it to work again and spends tokens, so that is asked about first; with one at work Enter sends at once.
- A message keeps its id when it is tried again, by which the master knows it. One without an answer may have got through, and is then found among the items.
- Questions of the agent are answered in its terminal only; the tab leads there.
- The comments a person made on the diff's lines go with the dialog of the changes, not from here, which the tab says before it sends a task back.
