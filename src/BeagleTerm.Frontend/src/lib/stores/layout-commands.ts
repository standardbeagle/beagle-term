/**
 * Layout commands whose failure the user must hear about.
 *
 * Every layout mutation is optimistic: the frontend changes what it shows and sends a granular
 * `desktop:*` command. A write that did not land (the database locked by another process past the
 * store's busy timeout, a broken store) used to reach nobody — the backend's catch-all answered
 * with the ids of a payload that carried none — so the window went on showing a layout the
 * database did not hold, and the next reload silently "undid" it. Sent through `rpc.ts`, the
 * command carries a correlation id, the backend answers `{method}:result` / `{method}:error`, and
 * an error becomes a toast in the window that made the change and nowhere else.
 *
 * A dropped link or a silent backend is not reported here: the connection UI already says the
 * link is down, and the command is not known to have failed.
 *
 * Each command also carries an `originRequestId`, which the daemon echoes in the `desktop.changed`
 * it announces the write with. That is how this window knows the change it is told about is the
 * one it already shows (desktop-sync.ts), and does not apply it a second time.
 */

import { tryRequest } from './rpc';
import { editKeys, ownLayoutEdits } from './own-edits';
import { hostDidNotAnswer } from './given-list.svelte';
import { notificationStore } from './notifications.svelte';
import { clipName } from '$lib/utils/clip-name';

export type LayoutCommand =
  | 'desktop:create'
  | 'desktop:close'
  | 'desktop:rename'
  | 'desktop:setHomeHost'
  | 'desktop:reorder'
  | 'desktop:addProcess'
  | 'desktop:removeProcess'
  | 'desktop:updateProcess'
  | 'desktop:recordAttachment'
  | 'desktop:setPlacement'
  | 'desktop:setDockColumns'
  | 'desktop:moveProcess';

/** Origin ids of this window's own recent writes, oldest first. Bounded: an echo arrives in ms. */
const ownEdits: string[] = [];
const OWN_EDITS_MAX = 256;

/**
 * An `originRequestId` for a layout write this window makes. Every one carries it, a shutdown and a reattach too: two
 * windows can share a backend (the app and a browser), and a change without it is taken by both for their own.
 */
export function ownEditId(): string {
  const id = crypto.randomUUID();
  ownEdits.push(id);
  if (ownEdits.length > OWN_EDITS_MAX) ownEdits.splice(0, ownEdits.length - OWN_EDITS_MAX);
  return id;
}

/** True when a desktop.changed origin is a write this window made. A blank id is never ours. */
export function isOwnEdit(originRequestId: unknown): boolean {
  return typeof originRequestId === 'string' && originRequestId !== '' && ownEdits.includes(originRequestId);
}

/**
 * This window's own writes that nobody has answered yet, and how many it ever began. What is on screen already shows them, and
 * their owner may not have them: a listing it gives meanwhile is older than the window (desktop-sync `listNow`).
 */
const WRITES_WAIT_MS = 5000;
const unanswered = new Set<Promise<void>>();
let begun = 0;
export const ownWrites = {
  begun: (): number => begun,
  /** Resolves once each is answered; undefined when none waits. At most a few seconds: one host that is slow holds up no other's listing. */
  answered(): Promise<unknown> | undefined {
    if (unanswered.size === 0) return undefined;
    let timer: ReturnType<typeof setTimeout>;
    const bound = new Promise<void>((resolve) => { timer = setTimeout(resolve, WRITES_WAIT_MS); });
    return Promise.race([Promise.all(unanswered), bound]).finally(() => clearTimeout(timer));
  }
};

/** Test seam. */
export function resetOwnEdits(): void {
  ownEdits.length = 0;
  ownLayoutEdits.reset();
  unanswered.clear();
}

/** What the user did, for the warning that it was not saved. */
const DONE: Record<LayoutCommand, string> = {
  'desktop:create': 'The new desktop',
  'desktop:close': 'Closing the desktop',
  'desktop:rename': "The desktop's new name",
  'desktop:setHomeHost': "The desktop's home host",
  'desktop:reorder': 'The order of the desktops',
  'desktop:addProcess': 'The new terminal or panel',
  'desktop:removeProcess': 'Taking it off the desktop',
  'desktop:updateProcess': 'The change to a terminal or panel',
  'desktop:recordAttachment': 'Something open on this desktop',
  'desktop:setPlacement': 'The new place in the dock',
  'desktop:setDockColumns': "The dock's column layout",
  'desktop:moveProcess': 'The move to another desktop'
};

/** "“pwsh” was not saved": the thing by its own name when the command carries one, cut short: it can be a whole command line. */
function whatWasRefused(type: LayoutCommand, payload: Record<string, unknown>): string {
  const name = type === 'desktop:addProcess' ? (payload.process as { name?: unknown } | undefined)?.name : undefined;
  return typeof name === 'string' && name.trim() !== '' ? `“${clipName(name.trim(), 60)}”` : DONE[type];
}

/**
 * @param away Called instead of the toast when the desktop's own host did not answer, with that host: the caller may keep the change for it.
 */
export function sendLayoutCommand(type: LayoutCommand, payload: Record<string, unknown>, away?: (host: string) => void): void {
  const originRequestId = ownEditId();
  ownLayoutEdits.sent(originRequestId, editKeys(type, payload));
  begun++;
  const write: Promise<void> = tryRequest(type, { ...payload, originRequestId }).then((outcome) => {
    ownLayoutEdits.answered(originRequestId, outcome.ok);
    if (outcome.ok || outcome.error.code !== 'backend') return;
    const host = (outcome.error.payload as { host?: unknown } | undefined)?.host;
    if (away && typeof host === 'string' && hostDidNotAnswer(outcome.error)) return away(host);
    notificationStore.showToast(
      'Desktop layout not saved',
      `${whatWasRefused(type, payload)} was not saved. ${outcome.error.message}. This change may be gone after a reload.`,
      'warning',
      { groupKey: 'layout:not-saved' }
    );
  }).finally(() => unanswered.delete(write));
  unanswered.add(write);
}
