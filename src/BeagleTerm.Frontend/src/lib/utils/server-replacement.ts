/**
 * Replacing older session servers, as progress the app-wide header can show.
 *
 * After an upgrade every connected host is found on an older server (`connection:olderServerAttached`)
 * and the user answers it once: Replace all. Each replace is a `connection:replaceServer` whose
 * outcome arrives as ordinary connection state — the host drops, reconnects and comes back
 * `connected` on the new build, or `failed`, or comes back on the older server again (the upgrade
 * failed on the host and the previous server was kept). This module is the pure half: one item
 * per host being replaced and the transitions those reports make, plus the header's model. The
 * connection store owns the items and the only function that starts a replace.
 */
import { nameList } from './notification-coalesce';

export type ReplacePhase = 'sent' | 'running' | 'done' | 'failed';

export interface ReplaceItem {
  key: string;
  phase: ReplacePhase;
  /**
   * The host has been seen down since the replace was sent. Only then does `connected` mean the
   * NEW server: the old connection is still up, and connected, until the replacement drops it.
   */
  seenDown: boolean;
  /** Why it failed, in words for the header's list. */
  error?: string;
  startedAt: number;
}

/**
 * A replace still unanswered after this long is reported as failed (with Retry) rather than
 * spinning forever. Generous: a cold deploy of the payload to a slow host takes minutes, and the
 * backend reports a reconnect loop's end as `failed` itself well inside it.
 */
export const REPLACE_ANSWER_CAP_MS = 5 * 60_000;

export function startReplace(key: string, now: number): ReplaceItem {
  return { key, phase: 'sent', seenDown: false, startedAt: now };
}

export function isInFlight(item: ReplaceItem): boolean {
  return item.phase === 'sent' || item.phase === 'running';
}

/** The host's connection state changed while it was being replaced. */
export function onReplaceState(item: ReplaceItem, state: string, error?: string): ReplaceItem {
  if (!isInFlight(item)) return item;
  if (state === 'failed') {
    return { ...item, phase: 'failed', error: error || 'The host could not be reconnected.' };
  }
  if (state === 'connected') {
    return item.seenDown ? { ...item, phase: 'done' } : item;
  }
  // connecting / reconnecting / disconnected: the replacement is under way.
  return { ...item, phase: 'running', seenDown: true };
}

/** The backend's answer to `connection:replaceServer`. Null: there was nothing to replace. */
export function onReplaceReply(
  item: ReplaceItem,
  reply: { ok: true; started: boolean } | { ok: false; error: string }
): ReplaceItem | null {
  if (!isInFlight(item)) return item;
  if (!reply.ok) return { ...item, phase: 'failed', error: reply.error };
  // Not started: the host is no longer connected, or no longer on an older server — either way
  // there is nothing left for this item to report.
  return reply.started ? item : null;
}

/** The host came back on the older server: the upgrade failed there and the old one was kept. */
export function onOlderServerAgain(item: ReplaceItem, detail?: string | null): ReplaceItem {
  if (item.phase === 'failed') return item;
  return { ...item, phase: 'failed', error: detail || 'It kept its older server.' };
}

/** Past the cap with no verdict. */
export function onReplaceTimeout(item: ReplaceItem): ReplaceItem {
  if (!isInFlight(item)) return item;
  return { ...item, phase: 'failed', error: 'No answer from the host.' };
}

// --- The header -------------------------------------------------------------------------------

export interface HostRef {
  key: string;
  label: string;
}

export interface HeaderReplaceModel {
  /** The one button: offer, progress (disabled), or retry. */
  primary: {
    kind: 'offer' | 'progress' | 'retry';
    label: string;
    /** What the button does, said plainly (title / aria-description). */
    title: string;
    /** Hosts it acts on; empty while in progress. */
    keys: string[];
  };
  /** Hosts still on an older server and not being replaced. */
  offer: HostRef[];
  /** Replaces that failed, each retryable on its own. */
  failed: (HostRef & { error: string })[];
  progress: { settled: number; total: number } | null;
}

function consequence(hosts: readonly string[]): string {
  const where = hosts.length === 1 ? hosts[0] : nameList(hosts);
  return `Restarts the session server on ${where} with this app's build. ` +
    `The terminals and agent chats it held are restarted automatically.`;
}

/**
 * What the header shows, or null when nothing is older and nothing is being or failed to be
 * replaced (it disappears). `older` is every host on an older server; `items` the replaces this
 * page started, labelled.
 */
export function headerReplaceModel(
  older: readonly HostRef[],
  items: readonly (ReplaceItem & { label: string })[]
): HeaderReplaceModel | null {
  const tracked = new Set(items.filter((i) => i.phase !== 'done').map((i) => i.key));
  const offer = older.filter((h) => !tracked.has(h.key));
  const failed = items
    .filter((i) => i.phase === 'failed')
    .map((i) => ({ key: i.key, label: i.label, error: i.error ?? 'Failed.' }));
  const flying = items.filter(isInFlight);
  if (offer.length === 0 && failed.length === 0 && flying.length === 0) return null;

  const progress = flying.length > 0
    ? { settled: items.length - flying.length, total: items.length }
    : null;

  let primary: HeaderReplaceModel['primary'];
  if (progress) {
    primary = {
      kind: 'progress',
      label: progress.total === 1 ? 'Replacing server…' : `Replacing ${progress.settled}/${progress.total}…`,
      title: `Replacing the session server on ${nameList(flying.map((i) => i.label))}.`,
      keys: []
    };
  } else if (offer.length > 0) {
    primary = {
      kind: 'offer',
      label: offer.length === 1 ? 'Replace server' : `Replace all (${offer.length})`,
      title: `${offer.length === 1 ? `${offer[0].label} is` : `${nameList(offer.map((h) => h.label))} are`} ` +
        `running an older session server than this app. ${consequence(offer.map((h) => h.label))}`,
      keys: offer.map((h) => h.key)
    };
  } else {
    primary = {
      kind: 'retry',
      label: failed.length === 1 ? 'Retry replace' : `Retry all (${failed.length})`,
      title: `Replacing failed on ${nameList(failed.map((f) => f.label))}. Try again: ${consequence(failed.map((f) => f.label))}`,
      keys: failed.map((f) => f.key)
    };
  }
  return { primary, offer, failed, progress };
}
