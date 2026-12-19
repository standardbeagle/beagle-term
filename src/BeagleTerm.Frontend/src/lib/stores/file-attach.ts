/**
 * Files dropped or pasted into a terminal on the desktop: each is put on that terminal's host and the text to type
 * for them is returned, for the caller to put at the prompt (the terminal's own paste for a program, the command
 * input for the console). One mechanism with the phone's attach button (host-file-transfer.ts); the host decides where
 * each file goes and how its path is typed.
 */
import { tryRequest } from '$lib/stores/rpc';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { attachToHost, insertTextFor, type AttachedFile, type TryRequest } from '$lib/utils/host-file-transfer';

export interface FileAttachDeps {
  tryRequest: TryRequest;
  notify(title: string, body: string): void;
}

const defaultDeps: FileAttachDeps = {
  tryRequest,
  notify: (title, body) => notificationStore.showToast(title, body, 'error')
};

/**
 * Puts `files` on the host of `sessionManagerId`'s terminal and returns the text to insert, or null when nothing was
 * attached (the user has been told why). A file that fails is reported and left out; the rest still go in. Folders
 * cannot be read in the page: `folders` says how many were left out, and the user is told to drop them on a listing.
 */
export async function attachFilesText(
  files: readonly File[],
  sessionManagerId: string | null | undefined,
  options: { folders?: number } = {},
  deps: FileAttachDeps = defaultDeps
): Promise<string | null> {
  const title = files.length === 1 ? 'Could not attach the file' : 'Could not attach a file';
  if (options.folders) {
    deps.notify('Folders are not attached', 'Drop a folder on a directory listing to copy it to the host.');
  }
  if (!files.length) return null;
  if (!sessionManagerId) {
    deps.notify(title, 'This terminal is not connected to its host yet.');
    return null;
  }
  const attached: AttachedFile[] = [];
  for (const file of files) {
    try {
      attached.push(await attachToHost(file, file.name, { sessionManagerId }, deps.tryRequest));
    } catch (err) {
      deps.notify(title, `${file.name}: ${err instanceof Error ? err.message : String(err)}`);
    }
  }
  return attached.length ? insertTextFor(attached) : null;
}

/** `text` added to what is already at a prompt: after a space, so it is an argument of its own. */
export function appendToInput(current: string, text: string): string {
  if (!current) return text;
  return /\s$/.test(current) ? current + text : `${current} ${text}`;
}
