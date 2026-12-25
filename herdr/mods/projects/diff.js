// What a task changed, read with git from the person's own clone. `git` runs one command there.

/** Lines of one file's diff that are shown; more would only be scrolled past. */
const MAX_LINES = 20000;

/**
 * Gets a pushed change into the clone and lists its files. Only fetches: the branches, the index and the files of the
 * clone stay as they are.
 */
export async function loadChange(git, change) {
  if (!change.baseBranch) throw new Error(`${change.repository} is not in the master's catalog, so its base branch is not known.`);
  const fetched = await git(["fetch", "--no-tags", "origin", `refs/heads/${change.branch}`, `refs/heads/${change.baseBranch}`]);
  // A branch deleted after the task ended cannot be fetched, but its commit may be here from before.
  if ((await git(["cat-file", "-e", `${change.commitSha}^{commit}`])).code !== 0) {
    throw new Error(fetched.code !== 0 ? said(fetched) : `The commit ${change.commitSha.slice(0, 10)} is no longer on ${change.branch}.`);
  }
  // Three dots: what the branch changed since it left its base, whatever happened on the base since.
  const range = `refs/remotes/origin/${change.baseBranch}...${change.commitSha}`;
  const listed = await git(["diff", "--raw", "--numstat", "-z", "--no-renames", "--no-ext-diff", range]);
  if (listed.code !== 0) throw new Error(said(listed));
  return { range, files: parseFiles(listed.stdout) };
}

/** The lines of one file's diff, ready to draw. */
export async function loadFile(git, range, path) {
  const shown = await git(["--literal-pathspecs", "diff", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", range, "--", path]);
  if (shown.code !== 0) throw new Error(said(shown));
  return diffRows(shown.stdout);
}

const said = (result) => (result.stderr || result.stdout).trim();

/** The files of `git diff --raw --numstat -z`: a status and a path for each, then the lines added and removed. */
export function parseFiles(text) {
  const files = new Map();
  const parts = text.split("\0");
  for (let i = 0; i < parts.length; i += 1) {
    if (parts[i].startsWith(":")) {
      const status = parts[i].split(" ")[4][0];
      i += 1;
      files.set(parts[i], { path: parts[i], status, added: 0, removed: 0, binary: false });
      continue;
    }
    const [, added, removed, path] = /^(\d+|-)\t(\d+|-)\t([\s\S]+)$/.exec(parts[i]) ?? [];
    if (path) Object.assign(files.get(path), added === "-" ? { binary: true } : { added: Number(added), removed: Number(removed) });
  }
  return [...files.values()];
}

/** One file's diff as rows: a hunk's head (`@`), or a line added (`+`), removed (`-`) or kept (` `) with its number. */
export function diffRows(text) {
  const lines = text.replace(/\n$/, "").split("\n");
  const first = lines.findIndex((line) => line.startsWith("@@"));
  if (first < 0) return [{ kind: "", text: lines.some((line) => line.startsWith("Binary files")) ? "A binary file." : "No lines changed." }];
  let before = 0;
  let after = 0;
  const rows = lines.slice(first, first + MAX_LINES).map((line) => {
    const hunk = /^@@ -(\d+)(?:,\d+)? \+(\d+)/.exec(line);
    if (hunk) {
      [before, after] = [Number(hunk[1]), Number(hunk[2])];
      return { kind: "@", text: line };
    }
    const kind = line[0];
    if (kind === "\\") return { kind: "", text: line.slice(2) };
    const number = kind === "-" ? before : after;
    if (kind !== "+") before += 1;
    if (kind !== "-") after += 1;
    return { kind, number, text: spaced(line.slice(1).replace(/\r$/, "")) };
  });
  if (lines.length - first > MAX_LINES) rows.push({ kind: "", text: `Only the first ${MAX_LINES} lines are shown.` });
  return rows;
}

/** Herdr draws a tab as nothing, so each becomes the spaces to the next stop of four. */
function spaced(line) {
  let text = "";
  for (const char of line) text += char === "\t" ? " ".repeat(4 - (text.length % 4)) : char;
  return text;
}
