import { tryRequest } from '$lib/stores/rpc';

export type PickKind = 'files' | 'folders';

export type PickOutcome = { ok: true; paths: string[] } | { ok: false; error: string };

/**
 * Asks the backend to show the window's native picker and returns the real local paths chosen. An
 * empty list is a cancel, not a failure. This cannot be an `<input type="file">`: a browser hides the
 * path, and a transfer reads the file on this machine by path.
 *
 * The user may take as long as they like — the backend heartbeats a request that is still open, so
 * the deadline here is on silence and never fires while the dialog is up.
 */
export async function pickLocalPaths(kind: PickKind, title?: string): Promise<PickOutcome> {
  // A titled pick is a single choice (the backend's picker takes one item when it is given a title).
  const outcome = await tryRequest<{ paths?: unknown }>('dialog:pick', title ? { kind, title } : { kind });
  if (!outcome.ok) return { ok: false, error: outcome.error.message };
  const raw = outcome.value?.paths;
  const paths = Array.isArray(raw) ? raw.filter((p): p is string => typeof p === 'string' && p.length > 0) : [];
  return { ok: true, paths };
}
