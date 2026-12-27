// What the overview shows, worked out from the master's cards, the projects and Herdr's own lists.

export const COLUMNS = [
  { id: "drafts", title: "Drafts" },
  { id: "queued", title: "Queued" },
  { id: "working", title: "In Progress" },
  { id: "done", title: "Done" },
];

/** The column a card belongs to, or null for a task in review, which is only in the list above the board. */
export function columnOf(card) {
  switch (card.status) {
    case "Draft": return "drafts";
    case "Queued": return "queued";
    case "InReview": return null;
    case "Done": case "Cancelled": case "Failed": return "done";
    default: return "working";
  }
}

/** What a task that waits for a person does, in a word, or null for one that does not wait. */
export function waitOf(card) {
  if (!card.waiting) return null;
  return card.status === "Stopped" ? "stopped" : card.status === "Failed" ? "failed" : "waiting";
}

/** Why a task waits for a person, led by what happened to it. */
export function reasonOf(card) {
  const note = card.note ?? "";
  if (card.status === "InReview") return note;
  const wait = waitOf(card);
  // A click opens the terminal anyway, so where an agent waits is left out before what it asks permission for.
  if (wait === "waiting") return `Reason: ${note.replace(/^Waiting in the herdr terminal: /, "")}`;
  // The master's own words for a stopped task, and for a failed one without an error, say what happened already.
  const lead = wait === "failed" ? "Failed" : "Stopped";
  return !note ? `${lead}.` : /^(Stopped|Stopping|Failed)[:.]/.test(note) ? note : `${lead}: ${note}`;
}

/** The word on a card for what its column does not tell: why it waits, or how it ended. Null when the column says it all. */
export function stateOf(card) {
  return waitOf(card) ?? { Done: "done", Cancelled: "cancelled" }[card.status] ?? null;
}

/** The tasks that wait for a person: agents that wait hold a worker, so they come first, then stopped and failed tasks. */
export function attentionOf(cards) {
  return ["waiting", "stopped", "failed"].flatMap((wait) => cards.filter((card) => waitOf(card) === wait));
}

/** The tasks in review, the one waiting longest first. They hold up nothing, so they are listed after the others. */
export function reviewsOf(cards) {
  return cards.filter((card) => card.status === "InReview").sort((a, b) => Date.parse(a.updatedAt) - Date.parse(b.updatedAt));
}

/**
 * What a person can do with a task outside a review, by the master's names for it. Nothing while its worker has not
 * confirmed a stop, which the task's note says then. Those with `asks` open a dialog first.
 */
export function stepsOf(card) {
  switch (card.status) {
    case "Queued": case "Assigned": case "Running": return [{ command: "stop", label: "Stop" }];
    case "Stopped": return card.stopping ? [] : [
      { command: "continue", label: "Continue" },
      { command: "requeue", label: "Back to the queue", asks: true },
      { command: "cancel", label: "Cancel", asks: true },
    ];
    case "Failed": case "Cancelled": return [{ command: "retry", label: "Start again", asks: true }];
    default: return [];
  }
}

/** The tab an agent works on a task in, on any machine, or null while no agent does. */
export function tabOf(task, panes, terminals) {
  // A worker calls the tab of a task's terminal after the working copy's folder, which is the task's id.
  const addresses = new Set(terminals.filter((t) => t.labels?.["agentswarm.worker"] && t.labels["herdr.tab"] === task).map((t) => t.address));
  return panes.find((pane) => addresses.has(pane.terminal) && (pane.status || pane.program?.agent))?.tab ?? null;
}

/** Whether a task belongs to a project: by the master's workspace it is on, or by its repository, members included. */
export function isOf(project, card) {
  return project.workspaces.some((w) => (card.workspace && w.workspace === card.workspace) || [w.repository, ...w.members].includes(card.repository));
}

/**
 * The person's folder a task's work belongs in, or null if no project lists it. A task on a workspace of the master goes by that
 * workspace's name, and where no folder names it by its root, which is the task's repository.
 */
export function workspaceFor(projects, card) {
  const all = projects.flatMap((project) => project.workspaces);
  return (card.workspace && all.find((w) => w.workspace === card.workspace)) || (all.find((w) => w.repository === card.repository) ?? null);
}

/** What a task is on, for a person to read. */
export const targetOf = (card) => card.workspace ?? card.repository;

/** Why a task has no folder. */
export const noFolderFor = (card) => `No workspace in projects.json has ${card.workspace ? `the workspace "${card.workspace}" or ` : ""}the repository "${card.repository}"`;

/** The whole minutes since a time. */
const minutesSince = (time, now) => Math.max(0, Math.floor((now - Date.parse(time)) / 60000));

/** The folder of a task's repository in the person's own clone, or null if no project lists the task's. */
export function folderOf(projects, card, path) {
  const folder = workspaceFor(projects, card)?.folder;
  return folder ? [folder, path].filter(Boolean).join("/") : null;
}

/** The tab with what a task changed in a repository. Branches are named once in a repository, titles are not. */
export const diffTab = (change) => `Diff: ${change.branch} (${change.repository})`;

/** The tab with the report of a task that changed nothing. The id tells tasks of one title apart. */
export const reportTab = (card) => `Report: ${card.title} (${card.id.slice(0, 8)})`;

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

/** A version without its commit. */
export const versionOf = (version) => `v${version.split("+")[0]}`;

/** What the panel says beside the overview's name; the overview has the version, the button and what went wrong. */
export const updateNote = (update) => (update?.updating ? "Updating…" : update?.available ? "Update available" : null);

/** How long the master may be away while it is replaced before that is an error, in milliseconds. */
const AWAY = 5 * 60000;

/**
 * What the overview says of the master's version. `update` is the master's last word on it, `asked` when an update was
 * asked for here or last seen under way, and `error` why the master does not answer now, if it does not.
 */
export function versionLine(update, asked, error, revision, now) {
  if (!update) return null;
  const away = Boolean(error) && asked != null && now - asked < AWAY;
  const going = update.updating || away;
  return {
    version: versionOf(update.current),
    going: !going ? null : `Updating to ${update.available ? versionOf(update.available) : "the next version"}${update.step && !away ? `: ${update.step.toLowerCase()}` : ""}…`,
    offer: !going && !error && update.available ? update.available : null,
    failed: !going && !error && update.error ? `The update to ${versionOf(update.available)} failed. ${update.error}` : null,
    problem: update.problem ?? null,
    // Older installers wrote none, so without a revision the mod is behind as well.
    modBehind: Boolean(update.modRevision) && update.modRevision !== revision,
    away,
  };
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

/** The workers by name with their tunnels, along with machines whose worker has never registered. */
export function workersOf(workers, tunnels) {
  const known = new Map(workers.map((worker) => [worker.id, { ...worker, tunnel: null }]));
  for (const tunnel of tunnels) known.set(tunnel.name, { id: tunnel.name, online: false, ...known.get(tunnel.name), tunnel });
  return [...known.values()].sort((a, b) => a.id.localeCompare(b.id));
}

/** What a worker was equipped with, and so not the platform it runs on, each with what to say of it. */
export function componentsOf(worker) {
  return (worker.components ?? []).filter(({ kind }) => kind !== "platform").map(({ name, kind, version, detail, problem, icon }) => ({
    name,
    icon,
    // Until it is there, or for one that brings none.
    otherIcon: kind === "agent" ? iconOf(name).path : "icons/program.svg",
    problem: Boolean(problem),
    about: problem ? `${name}: ${problem}` : [[name, version].filter(Boolean).join(" "), detail].filter(Boolean).join(" · "),
  }));
}

/** Why a worker's update failed and what became of the worker, or null. The master leaves the next try to a person. */
export function updateProblemOf({ update }) {
  if (!update?.error) return null;
  return `The update to ${versionOf(update.version)} failed; ${update.down ? "the worker stays off until it succeeds" : "the worker goes on as it was"}. ${update.error}`;
}

/** What a person can do with a worker; nothing if the master does not know its machine. */
export function controlsOf(worker) {
  const { tunnel } = worker;
  if (!tunnel) return [];
  const start = { label: "Start", command: "start" };
  if (!tunnel.runs) return [start];
  const stop = { label: "Stop", command: "stop" };
  const update = worker.update?.error ? [{ label: "Update", command: "update" }] : [];
  // Closed for the update, it can only start as the new version, so starting it is the update.
  if (update.length && worker.update.down) return [...update, stop];
  return [...(worker.online && !tunnel.workerProblem ? [stop] : [start, stop]), ...update];
}

/**
 * The failed commands still worth telling: not a start of a worker that is online by now, nor one whose worker has come or
 * gone since, nor an update there is nothing left to try again of. A stop that did not reach a machine that is off stays, as its worker may go on once the machine is back.
 */
export function stillFailed(failed, workers) {
  return Object.fromEntries(Object.entries(failed).filter(([id, { command, online }]) => {
    const worker = workers.find((worker) => worker.id === id);
    const now = Boolean(worker?.online);
    return now === online && !(now && command === "start") && !(command === "update" && !worker?.update?.error);
  }));
}

/** Kinds of a task's events that read badly as they are. */
const EVENTS = { SessionStarted: "Session started", ReviewRequested: "Review requested" };

/** A task's latest event in one line: what it says, or its kind if it says nothing. */
export function eventOf(event) {
  if (!event) return "";
  return event.summary?.replace(/\s+/g, " ").trim() || (EVENTS[event.kind] ?? event.kind);
}
