// What the overview shows, worked out from the master's cards, the projects and Herdr's own lists.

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

/** The tab an agent works on a task in, on any machine, or null while no agent does. */
export function tabOf(task, panes, terminals) {
  // A worker calls the tab of a task's terminal after the working copy's folder, which is the task's id.
  const addresses = new Set(terminals.filter((t) => t.labels?.["agentswarm.worker"] && t.labels["herdr.tab"] === task).map((t) => t.address));
  return panes.find((pane) => addresses.has(pane.terminal) && (pane.status || pane.program?.agent))?.tab ?? null;
}

/** The repositories of a project's workspaces, members included. */
export function repositoriesOf(project) {
  return new Set(project.workspaces.flatMap((w) => [w.repository, ...w.members]).filter(Boolean));
}

/** The workspace to work out a task's spec in: the repository's own, or null if no project lists it. */
export function workspaceFor(projects, repository) {
  return projects.flatMap((project) => project.workspaces).find((w) => w.repository === repository) ?? null;
}

/** How long ago a time was, in one unit. */
export function ago(time, now) {
  const minutes = Math.max(0, Math.floor((now - Date.parse(time)) / 60000));
  if (minutes < 1) return "now";
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.floor(minutes / 60);
  return hours < 24 ? `${hours}h` : `${Math.floor(hours / 24)}d`;
}
