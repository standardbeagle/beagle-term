/**
 * Unsaved edits on the phone, kept across a reload — what the desktop keeps in the editor attachment's payload
 * (`identityPayload` + the draft). A phone writes no desktop layout (`mobile-import-boundary.test.ts`), so the draft
 * lives in this browser: the text, and the version of the file it was based on, so reopening it checks the file
 * on disk with the desktop's own rule (`restoredDraftConflict`) before anything is saved.
 *
 * Bounded: at most {@link MAX_DRAFTS} files, each no larger than the phone edits; the oldest goes first. A draft is
 * removed when it is saved, discarded, or reloaded over.
 */
import { EDIT_MAX_BYTES } from './file-view-model';

export const MAX_DRAFTS = 20;
const KEY = 'beagleterm.mobile.fileDrafts.v1';

export interface FileDraft {
  /** The host's route id, or '' for this computer: a path means nothing on another host. */
  host: string;
  path: string;
  content: string;
  /** The version of the file the draft was based on (`sha256:…`). */
  baseVersion: string;
  textEncoding: string | null;
  newline: string | null;
  /** When it was last changed (ms since the epoch). */
  at: number;
}

type Store = Pick<Storage, 'getItem' | 'setItem'>;

function defaultStore(): Store | null {
  try {
    return globalThis.localStorage ?? null;
  } catch {
    return null;
  }
}

function isDraft(v: unknown): v is FileDraft {
  const d = v as FileDraft;
  return !!d && typeof d === 'object' && typeof d.host === 'string' && typeof d.path === 'string'
    && typeof d.content === 'string' && typeof d.baseVersion === 'string' && typeof d.at === 'number';
}

export function loadDrafts(store: Store | null = defaultStore()): FileDraft[] {
  if (!store) return [];
  try {
    const raw = JSON.parse(store.getItem(KEY) ?? '[]');
    return Array.isArray(raw) ? raw.filter(isDraft) : [];
  } catch {
    return [];
  }
}

function write(drafts: FileDraft[], store: Store | null): boolean {
  if (!store) return false;
  try {
    store.setItem(KEY, JSON.stringify(drafts));
    return true;
  } catch {
    // Full storage: the draft is still in the open editor, only not kept across a reload.
    return false;
  }
}

export function findDraft(host: string, path: string, store: Store | null = defaultStore()): FileDraft | null {
  return loadDrafts(store).find((d) => d.host === host && d.path === path) ?? null;
}

/** Keeps `draft`, replacing any for the same file; false when it could not be kept (too large, or no storage). */
export function keepDraft(draft: FileDraft, store: Store | null = defaultStore()): boolean {
  if (draft.content.length > EDIT_MAX_BYTES) return false;
  const others = loadDrafts(store).filter((d) => !(d.host === draft.host && d.path === draft.path));
  const kept = [draft, ...others].sort((a, b) => b.at - a.at).slice(0, MAX_DRAFTS);
  return write(kept, store);
}

export function dropDraft(host: string, path: string, store: Store | null = defaultStore()): void {
  const drafts = loadDrafts(store);
  const rest = drafts.filter((d) => !(d.host === host && d.path === path));
  if (rest.length !== drafts.length) write(rest, store);
}

/** The drafts kept for one host, newest first. */
export function draftsFor(host: string, store: Store | null = defaultStore()): FileDraft[] {
  return loadDrafts(store).filter((d) => d.host === host).sort((a, b) => b.at - a.at);
}
