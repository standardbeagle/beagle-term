/**
 * "Save to this computer" in the desktop window (`files:saveLocal`, FileTransferHandler.SaveLocal.cs): a file on a
 * terminal's host, or an editor's buffer as it is on screen, written into this computer's Downloads folder by the
 * app. The app picks the folder and a free name; the reply says where it went. The 50 MB cap and the error words are
 * the app's. A phone saves through its own browser instead (host-file-transfer.ts `downloadFromHost` + `saveBlob`).
 */
import { tryRequest } from '$lib/stores/rpc';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { PathMatch } from './agent-path-links';
import type { MenuLink } from './link-actions';

export interface SaveLocalReply {
  savedTo: string;
  name: string;
  bytes: number;
}

/** What to save: a host file (a path, printed by `processId`'s terminal or absolute), or text under a name. */
export type SaveLocalRequest =
  | { path: string; processId?: string }
  | { text: string; name: string };

/** The menu model's path, from a printed path match. */
export function menuLinkOf(match: PathMatch): Extract<MenuLink, { kind: 'path' }> {
  return {
    kind: 'path',
    path: match.path,
    ...(match.line !== undefined ? { line: match.line } : {}),
    ...(match.column !== undefined ? { column: match.column } : {})
  };
}

/** The name an editor's buffer is saved under: the file's own. */
export function bufferFileName(path: string): string {
  return path.split(/[\\/]/).filter(Boolean).pop() || 'untitled.txt';
}

/**
 * Saves, and says where in words for a toast; a refusal is shown as the app worded it and answers null. Never throws.
 */
export async function saveToComputer(request: SaveLocalRequest, sessionManagerId?: string | null): Promise<string | null> {
  const outcome = await tryRequest<SaveLocalReply>(
    'files:saveLocal',
    { ...request, ...(sessionManagerId ? { sessionManagerId } : {}) },
    { timeoutMs: 60_000 }
  );
  if (!outcome.ok) {
    notificationStore.showToast('Could not save', outcome.error.message || 'The file could not be saved to this computer.', 'error');
    return null;
  }
  return `${outcome.value.name} is in ${folderOf(outcome.value.savedTo)}.`;
}

function folderOf(path: string): string {
  const i = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
  return i > 0 ? path.slice(0, i) : path;
}
