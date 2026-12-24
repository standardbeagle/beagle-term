/**
 * The phone's file browser, viewer and editor (DESIGN.md "Files"), as pure rules: how a directory is ordered, what a
 * file opens as, what the note on a cut preview says, and whether a file may be edited here. The host does the
 * reading, decoding and comparing (`files:list` / `files:read` / `files:write`, the daemon's `filetree.list`,
 * `file.read`, `file.write`); nothing here parses a file.
 */
import { compareNames } from '$lib/utils/formats.svelte';
import { formatBytes } from '$lib/utils/format-bytes';

/** One entry of `files:list` (the daemon's `FileTreeEntry`). */
export interface FileEntry {
  name: string;
  path: string;
  /** The daemon's `filetree.list` kinds (`FileTreeRpcHandler`): a link is described by its target; a broken one stays `symlink`. */
  kind: 'dir' | 'file' | 'symlink';
  size: number;
  mtime?: string;
  link?: boolean;
  broken?: boolean;
}

/** How much of a file the viewer asks for. The host cuts it there, and says the file's real size. */
export const VIEW_MAX_BYTES = 512 * 1024;

/**
 * The largest file the phone edits. A save travels in one frame, which the web host bounds at 256 KB
 * (`DeviceSocketHub.MaxInboundBytes`); text can grow when it is sent, so this leaves room.
 */
export const EDIT_MAX_BYTES = 160 * 1024;

/** The bound a save's frame is checked against before it is sent (the host's 256 KB, less the envelope). */
export const SAVE_FRAME_MAX_BYTES = 250 * 1024;

/** The largest image shown inline (it is fetched whole, in slices, and decoded in the page). */
export const IMAGE_MAX_BYTES = 10 * 1024 * 1024;

const IMAGE_TYPES: Record<string, string> = {
  png: 'image/png',
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  gif: 'image/gif',
  webp: 'image/webp',
  avif: 'image/avif',
  bmp: 'image/bmp',
  ico: 'image/x-icon'
  // Not SVG: it is decoded to pixels in the page (the web host's CSP refuses a blob: image), which an SVG cannot be;
  // it opens as its text instead.
};

/** The image type a file name says, or null when it is not one the phone shows inline. */
export function imageTypeOf(name: string): string | null {
  const dot = name.lastIndexOf('.');
  return dot > 0 ? (IMAGE_TYPES[name.slice(dot + 1).toLowerCase()] ?? null) : null;
}

export function isDirectory(entry: FileEntry): boolean {
  return entry.kind === 'dir';
}

/** Folders first, then files; each by name, as a person reads them (`a2` before `a10`, case aside). */
export function sortEntries(entries: readonly FileEntry[]): FileEntry[] {
  const byName = { compare: compareNames };
  return [...entries].sort((a, b) => {
    const d = Number(isDirectory(b)) - Number(isDirectory(a));
    return d !== 0 ? d : byName.compare(a.name, b.name);
  });
}

/** `files:read`'s reply, as the phone uses it. */
export interface FileReadResult {
  path: string;
  content: string;
  /** The file's real length in bytes, not the length of what came back. */
  size: number;
  truncated: boolean;
  /** The content version a save must name; null for a cut preview or a host that reports none. */
  version: string | null;
  textEncoding: string | null;
  newline: string | null;
  mixedNewlines?: boolean;
  editable: boolean;
  /** Why the host says this is not text it will let anyone edit (a binary file, an encoding it cannot keep). */
  unsupportedReason: string | null;
}

/** The line a cut preview shows. Never silent: it names what is shown and the whole. */
export function truncationNote(read: Pick<FileReadResult, 'truncated' | 'size'>, shownBytes = VIEW_MAX_BYTES): string | null {
  if (!read.truncated) return null;
  return `Showing the first ${formatBytes(Math.min(shownBytes, read.size))} of ${formatBytes(read.size)}. The rest is not shown here.`;
}

/** Whether the host says this is a binary file (its words, `FileTextCodec.BinaryReason`). */
export function isBinary(read: Pick<FileReadResult, 'unsupportedReason'>): boolean {
  return /\bbinary\b/i.test(read.unsupportedReason ?? '');
}

export type EditRefusal =
  | { ok: true }
  | { ok: false; reason: 'scope' | 'truncated' | 'too-large' | 'unsupported' | 'unversioned'; text: string };

/**
 * Whether the phone may open this file for editing, and if not, why in the user's words. A save always names the
 * version that was read, so a file the host gave no version for (a cut preview, an older host) is not offered.
 */
export function canEdit(read: FileReadResult, scopes: readonly string[]): EditRefusal {
  if (!scopes.includes('terminal')) {
    return {
      ok: false,
      reason: 'scope',
      text: 'Editing needs “Full terminal” for this phone as well as “Transfer files”. Turn it on in BeagleTerm › Settings › Remote access on your computer.'
    };
  }
  if (read.truncated) return { ok: false, reason: 'truncated', text: 'Only part of this file is shown, so it cannot be edited here.' };
  if (read.size > EDIT_MAX_BYTES) {
    return { ok: false, reason: 'too-large', text: `It is larger than ${formatBytes(EDIT_MAX_BYTES)}, too large to edit from a phone.` };
  }
  if (!read.editable || read.unsupportedReason) {
    return { ok: false, reason: 'unsupported', text: read.unsupportedReason ?? 'This file cannot be edited as text.' };
  }
  if (!read.version) {
    return { ok: false, reason: 'unversioned', text: 'BeagleTerm on that computer is too old to check for changes before saving. Update it to edit here.' };
  }
  return { ok: true };
}

/** The bytes a request would put in one frame, to refuse a save the host would close the socket on. */
export function frameBytes(payload: unknown): number {
  return new TextEncoder().encode(JSON.stringify(payload)).length;
}
