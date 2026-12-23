/**
 * "Save to this computer" in the desktop window. A file on a terminal's host is a transfer (`transfer:download` into this
 * computer's Downloads folder): it streams at any size, and the transfer tray shows its progress and Cancel. An editor's
 * buffer as it is on screen is written by `files:saveLocal` (FileTransferHandler.SaveLocal.cs). The app picks the folder
 * and a free name either way, and the reply says where it went. A phone saves through its own browser instead.
 */
import { tryRequest } from '$lib/stores/rpc';
import { transferStore } from '$lib/stores/transfer.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { grewNote } from './transfer-note';
import type { PathMatch } from './agent-path-links';
import type { MenuLink } from './link-actions';

export interface SaveLocalReply {
  savedTo: string;
  name: string;
  bytes: number;
}

/** What to save: a host file by its absolute path, or text under a name. */
export type SaveLocalRequest =
  | { path: string }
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
  const session = sessionManagerId ? { sessionManagerId } : {};
  if ('path' in request) {
    const saved = await transferStore.run('transfer:download', { path: request.path, saveToDownloads: true, ...session });
    if (!saved.ok) {
      // A cancel is the user's own act: nothing to tell them.
      if (!/cancell?ed$/i.test(saved.error)) notSaved(saved.error);
      return null;
    }
    const where = saved.localPath ? whereIs(saved.localPath) : 'It is in the Downloads folder.';
    return [where, grewNote(saved.entry.asOf)].filter(Boolean).join(' ');
  }
  const outcome = await tryRequest<SaveLocalReply>('files:saveLocal', { ...request, ...session }, { timeoutMs: 60_000 });
  if (!outcome.ok) {
    notSaved(outcome.error.message);
    return null;
  }
  return whereIs(outcome.value.savedTo);
}

function notSaved(why: string): void {
  notificationStore.showToast('Could not save', why || 'The file could not be saved to this computer.', 'error');
}

function whereIs(path: string): string {
  return `${bufferFileName(path)} is in ${folderOf(path)}.`;
}

function folderOf(path: string): string {
  const i = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
  return i > 0 ? path.slice(0, i) : path;
}
