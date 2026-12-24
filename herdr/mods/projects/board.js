// What the overview shows, worked out from the master's cards and Herdr's own lists.

export const COLUMNS = [
  { id: "drafts", title: "Drafts" },
  { id: "queued", title: "Queued" },
  { id: "working", title: "Working" },
  { id: "waiting", title: "Needs you" },
  { id: "review", title: "In review" },
  { id: "done", title: "Done" },
];

/** The column a card belongs to. */
export function columnOf(card) {
  if (card.waiting) return "waiting";
  switch (card.status) {
    case "Draft": return "drafts";
    case "Queued": return "queued";
    case "InReview": return "review";
    case "Done": case "Cancelled": return "done";
    default: return "working";
  }
}

const URGENCY = { blocked: 0, done: 1, working: 2, idle: 3 };

/** The sessions of agents on every machine, those that wait for the person first. */
export function sessionsOf(panes, spaces, terminals) {
  const tasks = new Map(terminals.map((t) => [t.address, taskOf(t)]));
  const places = new Map(spaces.flatMap((space) => space.tabs.map((tab) => [tab.id, { space, tab }])));
  return panes
    .filter((pane) => pane.terminal && (pane.status || pane.program?.agent) && places.has(pane.tab))
    .map((pane) => {
      const { space, tab } = places.get(pane.tab);
      return { pane: pane.pane, tab: tab.id, name: tab.name, space: space.name, machine: space.machine, status: pane.status, task: tasks.get(pane.terminal) ?? null };
    })
    .sort((a, b) => (URGENCY[a.status] ?? 4) - (URGENCY[b.status] ?? 4) || a.space.localeCompare(b.space) || a.name.localeCompare(b.name));
}

// A worker calls the tab of a task's terminal after the working copy's folder, which is the task's id.
function taskOf(terminal) {
  return terminal.labels?.["agentswarm.worker"] ? terminal.labels["herdr.tab"] : undefined;
}

/** The repositories of a project's workspaces, members included. */
export function repositoriesOf(project) {
  return new Set(project.workspaces.flatMap((w) => [w.repository, ...w.members]).filter(Boolean));
}

/** The workspace to work out a task's spec in: the repository's own, or null if no project lists it. */
export function workspaceFor(projects, repository) {
  return projects.flatMap((project) => project.workspaces).find((w) => w.repository === repository) ?? null;
}

/** Whether a session belongs to a project: it is in one of its spaces, or runs a task of its repositories. */
export function sessionIn(project, session, cards) {
  if (project.workspaces.some((w) => w.space === session.space)) return true;
  const card = session.task && cards.find((c) => c.id === session.task);
  return Boolean(card) && repositoriesOf(project).has(card.repository);
}

/** How long ago a time was, in one unit. */
export function ago(time, now) {
  const minutes = Math.max(0, Math.floor((now - Date.parse(time)) / 60000));
  if (minutes < 1) return "now";
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.floor(minutes / 60);
  return hours < 24 ? `${hours}h` : `${Math.floor(hours / 24)}d`;
}
