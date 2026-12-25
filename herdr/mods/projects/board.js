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

/** The whole minutes since a time. */
const minutesSince = (time, now) => Math.max(0, Math.floor((now - Date.parse(time)) / 60000));

/** How long ago a time was, in one unit. */
export function ago(time, now) {
  const minutes = minutesSince(time, now);
  if (minutes < 1) return "now";
  if (minutes < 60) return `${minutes}m ago`;
  const hours = Math.floor(minutes / 60);
  return hours < 24 ? `${hours}h ago` : `${Math.floor(hours / 24)}d ago`;
}

/** How long something has been going on. */
export function lasting(since, now) {
  const minutes = minutesSince(since, now);
  if (minutes < 1) return "<1m";
  return minutes < 60 ? `${minutes}m` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
}

/** A card's time: how long the run has been going on for a task at work, for others when they last changed. */
export function timeOf(card, now) {
  return card.takenAt && columnOf(card) === "working" ? lasting(card.takenAt, now) : ago(card.updatedAt, now);
}

/** Herdr has no icon for Qwen Code, so the mod brings one, a glyph of one color. */
const ICONS = { claude: { path: "icons/claude.svg" }, qwen: { path: "mods/projects/qwen.svg", tint: true } };

/** The icon of an agent by the name workers call it, or null for a task that has none yet. */
export function iconOf(agent) {
  return agent ? ICONS[agent] ?? { path: "icons/agent.svg", tint: true } : null;
}

/** A count in thousands or millions with one decimal at most: 950, 12.3k, 2M. */
export function tokens(count) {
  if (count < 1000) return String(count);
  // From 999950 on, thousands would round to "1000k".
  const [scaled, unit] = count < 999950 ? [count / 1000, "k"] : [count / 1000000, "M"];
  return `${Number(scaled.toFixed(1))}${unit}`;
}

/** What a task spent: its tokens, and its cost if its model has a price. Empty before its first answer. */
export function spent(card) {
  if (!card.tokens) return [];
  const cost = card.costUsd;
  return cost == null ? [tokens(card.tokens)] : [tokens(card.tokens), cost > 0 && cost < 0.01 ? "<$0.01" : `$${cost.toFixed(2)}`];
}
