/**
 * A file pasted into a terminal — a screenshot, or a file copied in the file manager. A terminal program reads files
 * from the filesystem it runs on (Claude Code in WSL or over SSH cannot see this machine's clipboard), so the file is
 * put on the terminal's host and its PATH is pasted into the program, which is what Claude Code accepts as an
 * attachment. The same mechanism as a file dropped on a terminal and the phone's attach button
 * (host-file-transfer.ts; the host decides where it goes and how its path is typed).
 *
 * Pure, kept apart from pty-setup.ts so it can be tested without the emulator.
 */

/** The parts of `DataTransfer` read here. */
export interface ClipboardLike {
  readonly items?: ArrayLike<{ kind: string; type: string; getAsFile(): File | null }> | null;
  getData(format: string): string;
}

/**
 * The files a paste carries, when it should be pasted AS files: there is at least one, and there is no text. A
 * screenshot puts only an image on the clipboard, and a file copied in the file manager only the file; copying a
 * picture out of a page also puts its text or URL there, and pasting text into a terminal is what the user expects
 * in that case. Empty when the paste is text.
 */
export function pastedFiles(clipboard: ClipboardLike | null | undefined): File[] {
  if (!clipboard || clipboard.getData('text/plain')) return [];
  return clipboardFiles(clipboard);
}

/** The files beside the text of a paste: a picture copied out of a page. The text is pasted, and these can be offered. */
export function filesBesideText(clipboard: ClipboardLike | null | undefined): File[] {
  return clipboard?.getData('text/plain') ? clipboardFiles(clipboard) : [];
}

function clipboardFiles(clipboard: ClipboardLike): File[] {
  if (!clipboard.items) return [];
  const files: File[] = [];
  for (let i = 0; i < clipboard.items.length; i++) {
    const item = clipboard.items[i];
    if (item.kind !== 'file') continue;
    const file = item.getAsFile();
    if (file) files.push(file);
  }
  return files;
}
