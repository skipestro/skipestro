// projects.json: the person's projects, each with the workspaces sessions run in.

/** The projects in the file's text; throws an Error that says what is wrong with it. */
export function parseProjects(text) {
  const projects = JSON.parse(text.replace(/^\uFEFF/, "")).projects;
  if (!Array.isArray(projects)) throw new Error('"projects" must be a list');
  const seen = new Set();
  return projects.map((project) => {
    const name = required(project, "name", "A project");
    if (!Array.isArray(project.workspaces)) throw new Error(`${name}: "workspaces" must be a list`);
    return {
      name,
      workspaces: project.workspaces.map((workspace) => {
        const title = required(workspace, "name", `A workspace of ${name}`);
        const space = title === name ? name : `${name} / ${title}`;
        if (seen.has(space)) throw new Error(`${space} is listed twice`);
        seen.add(space);
        const { repository = null, members = [], workspace: named = null } = workspace;
        return { name: title, folder: required(workspace, "folder", space), space, repository, members, workspace: named };
      }),
    };
  });
}

function required(entry, field, what) {
  const value = entry?.[field];
  if (typeof value !== "string" || !value.trim()) throw new Error(`${what} has no "${field}"`);
  return value.trim();
}

const UNNAMED = /^New session \((\d+)\)$/;

/** The name of the next session in a space with tabs of these names, until its agent gives it a better one. */
export function nextSessionName(names) {
  const taken = new Set(names.map((name) => UNNAMED.exec(name)?.[1]));
  let number = 1;
  while (taken.has(String(number))) number += 1;
  return `New session (${number})`;
}

/**
 * What to call a tab after its session, or null to leave its name. Claude Code titles its terminal after the first
 * message; until then the title is its own name or, as it starts, the shell's. A name a person gave stays.
 */
export function nameFromTitle(tabName, title) {
  if (!UNNAMED.test(tabName)) return null;
  const text = (title ?? "").replace(/^[^\p{L}\p{N}~/]+/u, "").trim();
  return !text || text === "Claude Code" || /^([~/]|[A-Za-z]:\\)/.test(text) ? null : text;
}

/**
 * The commands that name the spaces and tabs AgentSwarm's workers run their sessions in, on any machine: a worker can
 * only give ids, in its terminals' labels, and Herdr makes unnamed ones of them. What has a name keeps it.
 */
export function namesForTasks(spaces, terminals) {
  const commands = [];
  for (const { address, state, labels } of terminals) {
    const task = labels?.["agentswarm.task"]?.trim();
    if (!task || state !== "live") continue;
    // The app's ids carry the machine a terminal's address does; the labels do not.
    const machine = address.slice(0, address.lastIndexOf("/") + 1);
    const space = spaces.find((s) => s.id === machine + labels["herdr.space"]);
    const tab = space?.tabs.find((t) => t.id === machine + labels["herdr.tab"]);
    if (space && !space.named) commands.push(["space.rename", { id: space.id, name: "Agent tasks" }]);
    if (tab && !tab.named) commands.push(["tab.rename", { id: tab.id, name: task }]);
  }
  return commands;
}
