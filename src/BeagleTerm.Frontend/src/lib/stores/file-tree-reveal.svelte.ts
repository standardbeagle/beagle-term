/**
 * "Reveal in file tree" from a terminal's link menu: the window's file tree is shown, and each directory between its
 * root and the file expands until the file's row is in view, marked and focused. One request at a time; a newer one
 * replaces it. The tree answers whether the file is under its root (`settle`), so the asker can say when it is not.
 */
import { flushSync } from 'svelte';

export interface RevealRequest {
  sessionManagerId: string;
  path: string;
  seq: number;
}

let current = $state<RevealRequest | null>(null);
let seq = 0;

/** Normalised for comparison: forward slashes, no trailing slash. */
export function revealKey(path: string): string {
  const p = path.replace(/\\/g, '/');
  return p.length > 1 ? p.replace(/\/+$/, '') : p;
}

/** Whether `dir` is `path` or one of its ancestors. */
export function isAncestorOrSelf(dir: string, path: string): boolean {
  const d = revealKey(dir);
  const p = revealKey(path);
  return p === d || p.startsWith(d === '/' ? '/' : d + '/');
}

export const fileTreeReveal = {
  get current(): RevealRequest | null {
    return current;
  },
  reveal(sessionManagerId: string, path: string): RevealRequest {
    current = { sessionManagerId, path: revealKey(path), seq: ++seq };
    flushSync();
    return current;
  },
  /** The tree reached the file, or found it is not under its root: the request is done either way. */
  settle(request: RevealRequest) {
    if (current?.seq === request.seq) current = null;
  }
};
