// The person's folders: where on this computer sessions on a workspace or a repository of the catalog start. The master knows none of them.
import { notify, pickFolder, setShared, shared } from "herdr";

const FOLDERS = "skipestro.folders";

let asking = false;

/** The folder of a place, or null until one was chosen. */
export const folderOf = (place) => shared(FOLDERS)?.[place.id] ?? null;

/** Keeps folders by the ids of their places. */
export const setFolders = (folders) => setShared(FOLDERS, { ...shared(FOLDERS), ...folders });

/** Has the person choose a place's folder, which is kept from then on. Null if they choose none. */
export async function chooseFolder(place) {
  // The system's window need not be in front, so another click may come while it is open.
  if (asking) return null;
  asking = true;
  try {
    const folder = await pickFolder({ prompt: `Use for ${place.name}` });
    if (folder) setFolders({ [place.id]: folder });
    return folder;
  } catch (e) {
    notify({ title: `No folder for ${place.name}`, body: String(e?.message ?? e), level: "warning" });
    return null;
  } finally {
    asking = false;
  }
}

/** The folder of a place, asked for if there is none yet. */
export const folderFor = async (place) => folderOf(place) ?? chooseFolder(place);
