import { readTextFile, setShared, shared } from "herdr";
import { projectsOf } from "./catalog.js";

// The Skipestro master on this computer, and the key of its API, which the installer lets the person read.
const MASTER = "http://localhost:5080";
const KEY_FILE = "C:/ProgramData/Skipestro/Access/api-key";

// Herdr's own words for it are only the address. It may also have given up on a master that is still at it.
const NO_ANSWER = "The master has not answered yet.";

let key = null;

class NotLetIn extends Error {}

/** Asks the master, with its key; one it no longer takes is read anew. */
async function ask(path, init = {}) {
  for (let fresh = key === null; ; fresh = true) {
    // Without a key it is asked all the same: a master from before it had one is content.
    if (fresh) key = (await readTextFile(KEY_FILE).catch(() => null))?.trim() || null;
    const response = await fetch(MASTER + path, { ...init, headers: { ...init.headers, ...(key ? { Authorization: `Bearer ${key}` } : {}) } });
    if (response.status !== 401) return response;
    if (fresh) throw new NotLetIn("The master does not let this panel in: run skipestro master install.");
  }
}

/** The board's cards. */
export async function cards() {
  const response = await ask("/board");
  if (!response.ok) throw new Error(response.status === 404 ? "The master is too old for the board." : `The master answered ${response.status}.`);
  return response.json();
}

const PROJECTS = "skipestro.projects";

/** The projects as the master last told them, so that sessions can be opened while it is away. */
export const lastProjects = () => shared(PROJECTS) ?? [];

/** The master's catalog. */
export const catalog = async () => found(await answerOf("/catalog"), "The master is too old for this panel.");

/** The catalog's name for the repository at an address, or what to add it as. */
export const lookup = async (url) => found(await answerOf(`/catalog/repository?url=${encodeURIComponent(url)}`), "The master is too old for this panel.");

/** The projects of the master's catalog. */
export async function projects() {
  const now = projectsOf(await catalog());
  // Every mod renders anew when a shared value is set.
  if (JSON.stringify(now) !== JSON.stringify(lastProjects())) setShared(PROJECTS, now);
  return now;
}

/** What the agent of a task said at the end of its last finished run, or null. */
export async function report(id) {
  const response = await ask(`/tasks/${id}`);
  if (!response.ok) throw new Error(`The master answered ${response.status}.`);
  return (await response.json()).report ?? null;
}

/** The conversation with a task's agent: the items after one, with all messages of people. */
export const chat = async (id, after) => found(await answerOf(`/tasks/${id}/chat?after=${after}`), "The master does not have this task, or is too old to show conversations.");

/** What was written on a task's pull requests. */
export const comments = async (id) => found(await answerOf(`/tasks/${id}/comments`), "The master does not have this task.");

/** The registered workers, and the tunnels to the machines the master can start and stop them on. */
export async function workers() {
  return Promise.all(["/workers", "/tunnels"].map(async (path) => {
    const response = await ask(path);
    if (!response.ok) throw new Error(`The master answered ${response.status}.`);
    return response.json();
  }));
}

/** The SVG of a component's icon by its hash, or null if the master has none. */
export async function componentIcon(hash) {
  const response = await ask(`/component-icons/${hash}`);
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`The master answered ${response.status}.`);
  return response.text();
}

/** What a task last pushed to a repository: the commit and the files it changed. The master fetches it first, which may take a while. */
export async function changedFiles(id, repository) {
  return found(await answerOf(`/tasks/${id}/diff?repository=${encodeURIComponent(repository)}`));
}

/** The rows of one of those files' diff, at that commit. */
export async function fileDiff(id, repository, commit, path) {
  const query = Object.entries({ repository, commit, path }).map(([name, value]) => `${name}=${encodeURIComponent(value)}`).join("&");
  return found(await answerOf(`/tasks/${id}/diff/file?${query}`));
}

async function answerOf(path, init) {
  try {
    return await ask(path, init);
  } catch (error) {
    throw error instanceof NotLetIn ? error : new Error(NO_ANSWER);
  }
}

async function found(response, missing = "The master has no such change; it may be too old to show any.") {
  if (response.ok) return response.json();
  throw new Error(response.status === 404 ? missing : await reasonOf(response));
}

/** Why the master refused, in its own words if it gave any. */
async function reasonOf(response) {
  try {
    const answer = JSON.parse(await response.text());
    const reason = answer.error ?? (answer.errors && Object.values(answer.errors).flat().join(" "));
    if (reason) return reason;
  } catch { /* no reason given */ }
  return `The master answered ${response.status}.`;
}

/** The master's version and a newer one there is, or null from a master too old to tell. */
export async function update() {
  const response = await ask("/update");
  return response.ok ? response.json() : null;
}

/** Posts to the master; throws an Error with its reason if it refuses, or saying that no answer came. */
export const post = (path, body) => send("POST", path, body ?? {});

/** Adds something to the catalog or replaces what has its name there. */
export const save = (kind, name, entry) => send("PUT", `/${kind}/${encodeURIComponent(name)}`, entry);

/** Takes something out of the catalog. */
export const remove = (kind, name) => send("DELETE", `/${kind}/${encodeURIComponent(name)}`);

async function send(method, path, body) {
  const response = await answerOf(path, body ? { method, headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) } : { method });
  if (!response.ok) throw new Error(await reasonOf(response));
}
