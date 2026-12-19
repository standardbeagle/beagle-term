/**
 * Keeps a "held in another window" (`held-elsewhere`) interruption true, and ends it the moment it is not.
 *
 * The interruption is raised when the daemon refuses this window a terminal (`process:error` with code
 * `held-elsewhere`) or hands it to another client (`process:displaced`). Nothing used to re-check it: the
 * other window closing, releasing the terminal, the terminal ending, or this window getting it some other
 * way left the card standing until the user dismissed it by hand. The daemon owns the fact — who holds each
 * terminal — and now says it to every window (`process:activity`'s `held`: `you` / `other` / `none`, and the
 * other holder's id; `gone` when the terminal is over). This watch applies it, so every window and the
 * phone read the same holder, and no window keeps its own opinion of it:
 *
 *  - `you`: this window holds it now (a takeover from any of its panes, a reattach): the card goes;
 *  - `none`: the holder let go (closed, detached, disconnected): the card goes and the pane reattaches;
 *  - `other` naming a different client: the card stays and its Take over names the new holder;
 *  - `gone`: the terminal ended: the card goes.
 *
 * A frame can be lost (a full queue, a dropped socket), so the standing entries are also re-checked against
 * the host's listing (`process:listActivity`, which carries the same `held` per caller) every
 * {@link HELD_RECHECK_MS} while any stand. A listing from a daemon that does not say `held` proves nothing,
 * and neither does a process missing from a listing taken from a host the entry does not name.
 */
import type { RpcOutcome } from './rpc';

export const HELD_RECHECK_MS = 20_000;

export type HeldView = 'you' | 'other' | 'none';

/** What the daemon says about one terminal's holder, as `process:activity` / `process:listActivity` carry it. */
export interface HolderFact {
  processId?: string;
  held?: string | null;
  holderClientId?: string | null;
  gone?: boolean | null;
}

/** What a standing `held-elsewhere` entry becomes on a fact. */
export type HeldVerdict =
  | { kind: 'keep' }
  | { kind: 'clear'; why: 'held-here' | 'gone' }
  | { kind: 'released' }
  | { kind: 'holder'; holderClientId: string };

/** The rule, pure. A fact without `held` (an older daemon) keeps the entry: it proves nothing. */
export function heldVerdict(fact: HolderFact, currentHolder: string | undefined): HeldVerdict {
  if (fact.gone) return { kind: 'clear', why: 'gone' };
  switch (fact.held) {
    case 'you': return { kind: 'clear', why: 'held-here' };
    case 'none': return { kind: 'released' };
    case 'other':
      return fact.holderClientId && fact.holderClientId !== currentHolder
        ? { kind: 'holder', holderClientId: fact.holderClientId }
        : { kind: 'keep' };
    default: return { kind: 'keep' };
  }
}

export interface StandingHeld {
  sessionId: string;
  sessionManagerId: string;
  holderClientId?: string;
}

export interface HeldWatchDeps {
  /** The `held-elsewhere` entries standing now. */
  standing(): StandingHeld[];
  /** The condition is over: drop the card (and its pane marker). */
  clear(sessionId: string): void;
  /** The holder let go: drop the card and attach this window's pane again, if it shows the terminal. */
  released(sessionId: string): void;
  /** Another client holds it now. */
  retarget(sessionId: string, holderClientId: string): void;
  /** One host's listing, routed by the session manager (the local default when empty). */
  listActivity(sessionManagerId: string): Promise<RpcOutcome<{ processes?: HolderFact[] }>>;
  on(type: 'process:activity', fn: (payload: HolderFact) => void): () => void;
  setInterval(fn: () => void, ms: number): unknown;
  clearInterval(handle: unknown): void;
}

export function createHeldElsewhereWatch(deps: HeldWatchDeps) {
  /** Applies one fact to the entry for its process, if one stands. True when something changed. */
  function apply(fact: HolderFact): boolean {
    if (!fact?.processId) return false;
    const entry = deps.standing().find((s) => s.sessionId === fact.processId);
    if (!entry) return false;
    const verdict = heldVerdict(fact, entry.holderClientId);
    switch (verdict.kind) {
      case 'keep': return false;
      case 'clear': deps.clear(entry.sessionId); return true;
      case 'released': deps.released(entry.sessionId); return true;
      case 'holder': deps.retarget(entry.sessionId, verdict.holderClientId); return true;
    }
  }

  let checking = false;

  /** Re-checks every standing entry against its host's listing. */
  async function recheck(): Promise<void> {
    if (checking) return;
    const standing = deps.standing();
    if (standing.length === 0) return;
    checking = true;
    try {
      const byManager = new Map<string, StandingHeld[]>();
      for (const s of standing) byManager.set(s.sessionManagerId, [...(byManager.get(s.sessionManagerId) ?? []), s]);
      for (const [sessionManagerId, entries] of byManager) {
        const outcome = await deps.listActivity(sessionManagerId);
        if (!outcome.ok) continue;
        const rows = outcome.value?.processes ?? [];
        // A daemon that says `held` on no row is from before the field (or lists nothing): a missing row then
        // proves nothing about an older daemon, so only a listing that speaks the field can say "gone".
        const speaks = rows.some((r) => typeof r.held === 'string');
        for (const entry of entries) {
          const row = rows.find((r) => r.processId === entry.sessionId);
          if (row) apply(row);
          // Absent from its own host's listing: it ended. Only for an entry that names its host — an unnamed one
          // was listed from the local default, which says nothing about a terminal on another host.
          else if (speaks && sessionManagerId) apply({ processId: entry.sessionId, gone: true });
        }
      }
    } finally {
      checking = false;
    }
  }

  function subscribe(): (() => void)[] {
    const off = deps.on('process:activity', (payload) => { apply(payload); });
    const timer = deps.setInterval(() => { void recheck(); }, HELD_RECHECK_MS);
    return [off, () => deps.clearInterval(timer)];
  }

  return { apply, recheck, subscribe };
}
