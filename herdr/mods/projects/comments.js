// A person's comments on the lines of a task's diff, kept on this machine until the task is sent back with them.
import { setShared, shared } from "herdr";

// By task. Herdr keeps a shared value over restarts; localStorage is apart for each tab and dialog.
const KEY = "agentswarm.comments";

/** The comments on a task, of all its repositories, in the order they were made. */
export function readComments(task) {
  return shared(KEY)?.[task] ?? [];
}

function write(task, comments) {
  const { [task]: before, ...others } = shared(KEY) ?? {};
  if (before || comments.length) setShared(KEY, comments.length ? { ...others, [task]: comments } : others);
}

/** Adds a comment, or puts it in place of the one with its id. */
export function saveComment(task, comment) {
  const comments = readComments(task);
  if (comments.some((c) => c.id === comment.id)) write(task, comments.map((c) => c.id === comment.id ? comment : c));
  else write(task, [...comments, { ...comment, id: `${Date.now().toString(36)}${Math.random().toString(36).slice(2, 6)}` }]);
}

/** Removes comments by their ids, or all of a task when none are given. */
export function dropComments(task, ids = null) {
  write(task, ids ? readComments(task).filter((c) => !ids.includes(c.id)) : []);
}

/** Whether a row of a diff is a line of the file, not a hunk's head or a remark of git. */
export const isLine = (row) => row?.kind === "+" || row?.kind === "-" || row?.kind === " ";

/** The row nearest to `to` that can be selected along with `from`: a selection stays within its hunk. */
export function reach(rows, from, to) {
  const step = to < from ? -1 : 1;
  let last = from;
  for (let i = from; i !== to + step && rows[i] && rows[i].kind !== "@"; i += step) if (isLine(rows[i])) last = i;
  return last;
}

/**
 * What a comment is tied to: the lines from one row to another and their numbers. Lines are numbered as in the changed
 * file; only when all of them are removed ones, which it no longer has, as in the base.
 */
export function anchorOf(rows, from, to) {
  const picked = rows.slice(Math.min(from, to), Math.max(from, to) + 1).filter(isLine);
  const kept = picked.filter((row) => row.kind !== "-");
  const numbered = kept.length ? kept : picked;
  const point = (row) => ({ kind: row.kind, number: row.number });
  return {
    start: point(picked[0]),
    end: point(picked.at(-1)),
    first: numbered[0].number,
    last: numbered.at(-1).number,
    removed: !kept.length,
    lines: picked.map((row) => row.kind + row.text),
  };
}

/** The rows a comment on the shown commit stands at, or null if they are not there. */
export function placeOf(rows, comment) {
  const find = (point) => rows.findIndex((row) => row.kind === point.kind && row.number === point.number);
  const [from, to] = [find(comment.start), find(comment.end)];
  return from < 0 || to < 0 ? null : { from, to };
}

/** The lines of a comment in words. */
export function linesOf(comment) {
  const range = comment.first === comment.last ? `line ${comment.first}` : `lines ${comment.first}-${comment.last}`;
  return comment.removed ? `removed ${range}` : range;
}

/**
 * A file's rows with its comments among them, each below its last line. Those made on another commit, whose numbers may
 * mean other lines now, come first and with their own lines.
 */
export function arrange(rows, comments, commit) {
  const below = new Map();
  const loose = [];
  for (const comment of comments) {
    const place = comment.commit === commit ? placeOf(rows, comment) : null;
    if (place) below.set(place.to, [...(below.get(place.to) ?? []), { comment }]);
    else loose.push({ comment, loose: true });
  }
  return [...loose, ...rows.flatMap((row, index) => [{ row, index }, ...(below.get(index) ?? [])])];
}

/** Breaks a text into lines of at most so many characters, at spaces where there are any. */
export function wrap(text, columns) {
  return text.split("\n").flatMap((line) => {
    const lines = [];
    let rest = line;
    while (rest.length > columns) {
      const space = rest.lastIndexOf(" ", columns);
      const cut = space > 0 ? space : columns;
      lines.push(rest.slice(0, cut));
      rest = rest.slice(space > 0 ? cut + 1 : cut);
    }
    return [...lines, rest];
  });
}

/** The most lines of the code a comment quotes; the agent has the rest in its working copy. */
const QUOTED = 60;

/**
 * What the agent is told: each comment with the lines it is on, then the other remarks. `commits` has the shown commit
 * of each repository of the task. A repository is named only among several, a commit only when it is an earlier one.
 */
export function messageOf(comments, remarks, commits) {
  const several = Object.keys(commits).length > 1;
  const sorted = [...comments].sort((a, b) => a.repository.localeCompare(b.repository) || a.path.localeCompare(b.path) || a.first - b.first);
  const parts = sorted.map((comment) => {
    const lines = comment.lines.length > QUOTED ? [...comment.lines.slice(0, QUOTED), "…"] : comment.lines;
    // Longer than any fence in the code itself, or that would end the quote.
    const fence = "`".repeat(Math.max(3, ...(lines.join("\n").match(/`+/g) ?? []).map((ticks) => ticks.length + 1)));
    const at = commits[comment.repository] === comment.commit ? "" : ` at ${comment.commit.slice(0, 10)}`;
    return `${several ? `${comment.repository}: ` : ""}${comment.path}, ${linesOf(comment)}${at}:\n${fence}diff\n${lines.join("\n")}\n${fence}\n${comment.text}`;
  });
  if (remarks) parts.push(parts.length ? `Other remarks:\n${remarks}` : remarks);
  return parts.join("\n\n");
}
