// The AgentSwarm master on this computer.
const MASTER = "http://localhost:5080";

/** The board's cards. */
export async function cards() {
  const response = await fetch(`${MASTER}/board`);
  if (!response.ok) throw new Error(response.status === 404 ? "The master is too old for the board." : `The master answered ${response.status}.`);
  return response.json();
}

/** What the agent of a task said at the end of its last finished run, or null. */
export async function report(id) {
  const response = await fetch(`${MASTER}/tasks/${id}`);
  if (!response.ok) throw new Error(`The master answered ${response.status}.`);
  return (await response.json()).report ?? null;
}

/** The registered workers, and the tunnels to the machines the master can start and stop them on. */
export async function workers() {
  return Promise.all(["/workers", "/tunnels"].map(async (path) => {
    const response = await fetch(MASTER + path);
    if (!response.ok) throw new Error(`The master answered ${response.status}.`);
    return response.json();
  }));
}

/** The SVG of a component's icon by its hash, or null if the master has none. */
export async function componentIcon(hash) {
  const response = await fetch(`${MASTER}/component-icons/${hash}`);
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`The master answered ${response.status}.`);
  return response.text();
}

/** The master's version and its update, or null from a master too old to tell. */
export async function update() {
  const response = await fetch(`${MASTER}/update`);
  return response.ok ? response.json() : null;
}

/** Posts to the master; throws an Error with its reason if it refuses, or saying that no answer came. */
export async function post(path, body) {
  let response;
  try {
    response = await fetch(MASTER + path, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body ?? {}),
    });
  } catch {
    // Herdr's own words for it are only the address. It may also have given up on a master that is still at it.
    throw new Error("The master has not answered yet.");
  }
  if (response.ok) return;
  let reason = `The master answered ${response.status}.`;
  try {
    const answer = JSON.parse(await response.text());
    reason = answer.error ?? (answer.errors ? Object.values(answer.errors).flat().join(" ") : reason);
  } catch { /* no reason given */ }
  throw new Error(reason);
}
