---
title: The Projects Panel in Herdr
---

`herdr/mods/projects` is a mod of the Herdr app: a flat list of the person's projects, the workspaces of each and the
sessions open in them. A session is a person's own Claude Code in a tab, not a task: the master learns of nothing until
the session creates a task through [MCP](mcp.md).

- `projects.json` lies in the app's folder, not in the master's catalog: it holds folders of one machine, and a
  project need not be known to the master. `repository` and `members` name the catalog's entries; the panel ignores them,
  they are for the session, whose skills can read the file.
- A workspace may be a root repository with members, or a member alone. A member alone suits tasks only if its catalog
  entry names no `Workspace`, since otherwise the master checks out the root as well ([tasks.md](tasks.md)).
- A workspace's space is found by its name (`<project> / <workspace>`), as `space.new` gives a mod no id. Renaming the
  space in Herdr therefore detaches it, and the next click opens a new one.
- A tab's name comes from the terminal title, which Claude Code sets itself after the first message, so the agent is asked
  for nothing. Only a tab still called `New session (n)` is renamed, and once: a name a person gave stays.
- The same mod names the spaces and tabs of the workers' sessions ([hc-runtime.md](hc-runtime.md)), on every machine
  Herdr is connected to: a worker only labels its terminals, and names are kept by the app, not by herdr-core. Without
  the mod they are called after the working copy's folder.
- Herdr overwrites its own layouts at every start and docks no mod into them, so the installer puts the panel into a
  copy named `projects`. That copy misses Herdr's later changes to `main`; delete it and install again to take them over.
