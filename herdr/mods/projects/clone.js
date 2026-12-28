// What git tells of a folder of the person's.
import { exec } from "herdr";

/** What git answers in a folder, or null if it refuses. */
async function git(folder, ...args) {
  const { code, stdout } = await exec("git", ["-C", folder, ...args]);
  return code === 0 ? stdout.trim() || null : null;
}

/** The address a folder was cloned from, without what is secret in it: a password, and over HTTP the user, who may be a token. */
export async function originOf(folder) {
  if (!await git(folder, "rev-parse", "--git-dir")) throw new Error(`${folder} is no git repository.`);
  const url = await git(folder, "remote", "get-url", "origin");
  if (!url) throw new Error(`${folder} has no remote "origin", which tells where workers can clone it from.`);
  return url.replace(/^(https?:\/\/)[^/@]*@/i, "$1").replace(/^([a-z+]+:\/\/[^/:@]+):[^/@]*@/i, "$1@");
}

/** The branch the remote of a folder starts from as far as the clone knows, or else the one checked out. */
export async function baseOf(folder) {
  const head = await git(folder, "symbolic-ref", "--short", "refs/remotes/origin/HEAD");
  return head?.replace(/^origin\//, "") ?? await git(folder, "branch", "--show-current") ?? "main";
}
