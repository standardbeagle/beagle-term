/**
 * An image pasted into a terminal. A terminal program reads images from the filesystem it runs on —
 * Claude Code in WSL or over SSH cannot see this machine's clipboard — so the image is stored on the
 * terminal's host (`terminal:pasteImage` → the daemon's `paste.saveImage`) and its PATH is pasted
 * into the program, which is what Claude Code accepts as an image attachment. See image-paste.ts.
 *
 * Pure helpers, kept apart from pty-setup.ts so they can be tested without the emulator.
 */

/** The image types the host will store. Anything else pastes as it always did (text, or nothing). */
export const PASTABLE_IMAGE_TYPES: ReadonlySet<string> = new Set([
  'image/png', 'image/jpeg', 'image/gif', 'image/webp', 'image/bmp'
]);

/** The host's limit (`PasteRpcHandler.MaxImageBytes`), checked here so a huge paste fails at once. */
export const MAX_PASTED_IMAGE_BYTES = 20 * 1024 * 1024;

/** The parts of `DataTransfer` read here. */
export interface ClipboardLike {
  readonly items?: ArrayLike<{ kind: string; type: string; getAsFile(): File | null }> | null;
  getData(format: string): string;
}

/**
 * The image a paste carries, when it should be pasted AS an image: there is one, and there is no
 * text. A screenshot puts only an image on the clipboard; copying a picture out of a page also puts
 * its text or URL there, and pasting text into a terminal is what the user expects in that case.
 */
export function pastedImage(clipboard: ClipboardLike | null | undefined): File | null {
  if (!clipboard?.items) return null;
  if (clipboard.getData('text/plain')) return null;
  for (let i = 0; i < clipboard.items.length; i++) {
    const item = clipboard.items[i];
    if (item.kind === 'file' && PASTABLE_IMAGE_TYPES.has(item.type)) {
      const file = item.getAsFile();
      if (file) return file;
    }
  }
  return null;
}

/**
 * The path as it is pasted into the program: bare when it is one word, double-quoted when it holds
 * a space (a Windows profile directory can), so the program reads it as one argument.
 */
export function pathForPaste(path: string): string {
  return /\s/.test(path) ? `"${path}"` : path;
}

/** The file's bytes as plain base64 (no `data:` prefix). */
export async function fileToBase64(file: Blob): Promise<string> {
  const bytes = new Uint8Array(await file.arrayBuffer());
  let binary = '';
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}
