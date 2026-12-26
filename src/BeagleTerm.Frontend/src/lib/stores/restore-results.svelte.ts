/**
 * One restoration result per owner (a desktop process, later an agent attachment): what the
 * restore path LEARNED about that owner's work, written by the code that already learns each fact
 * — the `sm:get-history` callback for console commands, the PTY verdicts for terminals.
 *
 * It is a barrier, not a guess (SPEC 3.7): the Inbox may only reconcile a thread once its owner
 * has a result, and an `unresolved` one reconciles nothing. Written from phase 1c-i; nothing reads
 * it until 2b-iii.
 */
import { SvelteMap, SvelteSet } from 'svelte/reactivity';

export type UnresolvedReason = 'history-failed' | 'not-connected' | 'unverified' | 'timeout' | 'no-turn-state';

export type RestoreResult =
  /** Console history read back: each rebuilt execution, by work key, as ended or still running. */
  | { kind: 'history-hydrated'; ended: Map<string, { exit?: number }>; running: string[] }
  /** Terminals verified against the daemon: work keys found alive, and found exited. */
  | { kind: 'live-verified'; alive: string[]; exited: string[] }
  | { kind: 'agent-attached' }
  | { kind: 'unresolved'; reason: UnresolvedReason };

function createRestoreResults() {
  const results = new SvelteMap<string, RestoreResult>();
  /** Owners whose console history was asked for and has not come yet: empty may still turn out not to be. */
  const reading = new SvelteSet<string>();

  return {
    /**
     * Records what restore learned about `ownerId`. A later result replaces an earlier one, except
     * that two `live-verified` results merge — an owner's terminals can be verified in more than
     * one pass (inline blocks, then a tile's own process).
     */
    settle(ownerId: string, result: RestoreResult) {
      reading.delete(ownerId);
      const held = results.get(ownerId);
      if (held?.kind === 'live-verified' && result.kind === 'live-verified') {
        const alive = new Set([...held.alive, ...result.alive]);
        const exited = new Set([...held.exited, ...result.exited]);
        for (const key of exited) alive.delete(key);
        results.set(ownerId, { kind: 'live-verified', alive: [...alive], exited: [...exited] });
        return;
      }
      results.set(ownerId, result);
    },
    /** Its history is being read; ends with the next {@link settle}. */
    begin(ownerId: string) { reading.add(ownerId); },
    isReading: (ownerId: string): boolean => reading.has(ownerId),
    get: (ownerId: string): RestoreResult | undefined => results.get(ownerId),
    forget(ownerId: string) { results.delete(ownerId); reading.delete(ownerId); },
    reset() { results.clear(); reading.clear(); }
  };
}

export const restoreResults = createRestoreResults();
