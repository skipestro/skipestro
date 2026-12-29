// What the conversation with a task's agent shows, worked out from the master's items and the comments on the pull requests.

/** Puts what the master told since into the items known: a person's message comes again, as it may have been read meanwhile. */
export function merged(items, news) {
  if (!news.length) return items;
  const byId = new Map(items.map((item) => [item.id, item]));
  for (const item of news) byId.set(item.id, item);
  return [...byId.values()].sort((a, b) => a.id - b.id);
}

/** The id after which there may be new items. */
export const lastOf = (items) => items.at(-1)?.id ?? 0;

/** What tells a comment from all others. An edited one is another, so it has to be looked at again. */
export const keyOf = (comment) => `${comment.repository}/${comment.id}`;

/** Whether a comment waits for a person to send it. One of a review asking for changes goes by itself. */
export const isOpen = (comment) => !comment.sent && !comment.byItself;

/**
 * Whether a comment goes along with the next message: as the person chose, else if its author may write to the repository. Where the
 * forge does not tell that, none does by itself.
 */
export const isPicked = (picks, comment) => picks.get(keyOf(comment)) ?? comment.mayWrite === true;

/** The choices after "All" or "None". Strangers' comments are only ever picked one by one. */
export const pickedAll = (comments, value) => new Map(comments.map((comment) => [keyOf(comment), value && comment.mayWrite !== false]));

/** The rows of the conversation: the items with the comments between them by their time, and tool calls in a row as one. */
export function rowsOf(items, comments) {
  const rows = [];
  const left = [...comments];
  const push = (row) => {
    const last = rows.at(-1);
    if (row.kind !== "tool") rows.push(row);
    else if (last?.kind === "tools") last.calls.push([row.text, row.detail]);
    else rows.push({ kind: "tools", id: row.id, calls: [[row.text, row.detail]] });
  };
  for (const item of items) {
    while (left.length && Date.parse(left[0].at) < Date.parse(item.at)) push({ kind: "comment", comment: left.shift() });
    push(item);
  }
  for (const comment of left) push({ kind: "comment", comment });
  return rows;
}

/** The time of day, with the date unless it was today. */
export function clockOf(at, now) {
  const time = new Date(at);
  const pad = (number) => String(number).padStart(2, "0");
  const clock = `${pad(time.getHours())}:${pad(time.getMinutes())}`;
  return time.toDateString() === new Date(now).toDateString() ? clock : `${pad(time.getDate())}.${pad(time.getMonth() + 1)}. ${clock}`;
}

/** The task's state in a word or two, with the theme's color for it. */
export function stateOf(view) {
  if (view.waiting) return { text: "Waits for you", color: "blocked" };
  return {
    Queued: { text: "Queued", color: "dim" },
    Assigned: { text: "Starting", color: "dim" },
    Running: { text: "Working", color: "working" },
    InReview: { text: "In review", color: "accent" },
    Failed: { text: "Failed", color: "blocked" },
    Done: { text: "Done", color: "done" },
  }[view.status] ?? { text: view.status, color: "dim" };
}

/** What is asked before a message that sets the agent to work again. */
export function questionOf(view, count, onDiff) {
  const along = count ? ` with ${count} ${count === 1 ? "comment" : "comments"}` : "";
  // The dialog of the changes sends those, this does not.
  const unsent = view.status === "InReview" && onDiff ? ` Your ${onDiff === 1 ? "comment" : `${onDiff} comments`} on the diff will not go with it.` : "";
  return `The agent is not working now. ${view.status === "InReview" ? "Send the task back to it" : "Let it go on"}${along}?${unsent}`;
}

/** What the field is for, under it. */
export function hintOf(view) {
  if (view.waiting) return "The agent reads it once the question in its terminal is answered";
  return {
    Queued: "The agent reads it when it starts",
    Assigned: "The agent reads it when it starts",
    Running: "The agent reads it before its next step or, if it cannot, after its turn",
    InReview: "What to change, or only the comments",
    Stopped: "The agent goes on with it",
  }[view.status] ?? "";
}
