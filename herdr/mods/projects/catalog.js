// The projects of the master's catalog with the places in them sessions run in, and the names of those sessions.

/** What is in no project is listed under this. */
const REST = "No project";

/**
 * The projects by name, each with its places: the workspaces and repositories in it. `id` tells places apart whatever project they are in,
 * `space` is the name of a place's space in Herdr. Those in no project come last, in a group with `rest`.
 */
export function projectsOf({ projects = {}, repositories, workspaces }) {
  const sorted = (names) => [...names].sort((a, b) => a.localeCompare(b));
  const place = (project, id, name, about) => ({ id, name, space: !project || name === project ? name : `${project} / ${name}`, members: [], workspace: null, ...about });
  const places = (project, of) => [
    ...sorted(of.workspaces).filter((name) => workspaces[name]).map((name) =>
      place(project, `workspace:${name}`, name, { workspace: name, repository: workspaces[name].root, members: Object.keys(workspaces[name].members) })),
    // A workspace often has the name of its root, and a space is found by its name alone.
    ...sorted(of.repositories).map((name) => place(project, `repository:${name}`, workspaces[name] ? `${name} (repository)` : name, { repository: name })),
  ];
  const listed = sorted(Object.keys(projects)).map((name) => ({ name, places: places(name, projects[name]) }));
  const grouped = new Set(listed.flatMap((project) => project.places).map(({ id }) => id));
  const rest = places(null, { repositories: Object.keys(repositories), workspaces: Object.keys(workspaces) }).filter(({ id }) => !grouped.has(id));
  return rest.length ? [...listed, { name: REST, rest: true, places: rest }] : listed;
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
 * The commands that name the spaces and tabs Skipestro's workers run their sessions in, on any machine: a worker can
 * only give ids, in its terminals' labels, and Herdr makes unnamed ones of them. What has a name keeps it.
 */
export function namesForTasks(spaces, terminals) {
  const commands = [];
  for (const { address, state, labels } of terminals) {
    const task = labels?.["skipestro.task"]?.trim();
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
