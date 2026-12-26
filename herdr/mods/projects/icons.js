// The icons that workers' components bring, as files in the app's folder, since Herdr draws nothing else.
import * as fs from "fs/promises";
import { appHome } from "herdr";
import { componentIcon } from "./master.js";

// Not in the mod's folder: a file saved there starts every copy of the mod anew.
const FOLDER = "agentswarm-icons";

/** What an icon is known by; it becomes a file's name, so nothing else a worker may have sent will do. */
const HASH = /^[0-9a-f]{64}$/;

export class Icons {
  constructor() {
    this.paths = new Map();
  }

  /** Where an icon lies for `svg()`; null while it is not there, or if the master has none. */
  path(hash) {
    return this.paths.get(hash) ?? null;
  }

  /** Gets the icons that are not there yet. One that fails is tried again the next time; the list does without it. */
  async load(hashes) {
    for (const hash of new Set(hashes)) {
      if (this.paths.has(hash) || !HASH.test(hash ?? "")) continue;
      try {
        const path = `${FOLDER}/${hash}.svg`;
        const file = `${appHome()}/${path}`;
        if (!await fs.exists(file)) {
          const text = await componentIcon(hash);
          if (text === null) {
            this.paths.set(hash, null);
            continue;
          }
          await fs.mkdir(`${appHome()}/${FOLDER}`, { recursive: true });
          await fs.writeFile(file, text);
        }
        this.paths.set(hash, path);
      } catch (e) {
        console.log(`The icon ${hash} cannot be had: ${e?.message ?? e}`);
      }
    }
  }
}
