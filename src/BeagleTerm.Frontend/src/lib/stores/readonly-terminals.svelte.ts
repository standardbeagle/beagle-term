/**
 * Which terminals are read-only (docs/features/readonly-terminals.md), and whether their feed has
 * ended — by the daemon's word, never decided here. The window uses it to mark the terminal and to
 * keep keystrokes from being sent: a read-only terminal has no program to type into, and the daemon
 * refuses input anyway (`read-only`), so a key is answered with a brief hint instead of vanishing.
 *
 * Fed by `process:activity` (`readonly`, `ended`), by the placement that shows one on a desktop
 * (`note`), and forgotten on `process:exited`.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { on } from './messages';
import { READONLY_HINT_MS } from '$lib/utils/readonly-terminal';

export type ReadonlyState = 'live' | 'ended';

interface ActivityFacts {
  processId?: string;
  readonly?: boolean | null;
  ended?: boolean | null;
}

function createReadonlyTerminals() {
  const states = new SvelteMap<string, ReadonlyState>();
  /** Processes showing the "input is not sent" hint now; each goes when its timer does. */
  const hints = new SvelteMap<string, true>();
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  let unsubs: Array<() => void> = [];

  function set(processId: string, next: ReadonlyState) {
    // Ended is final: a late `live` (an older notification) never revives it.
    if (states.get(processId) === next || states.get(processId) === 'ended') return;
    states.set(processId, next);
  }

  function applyActivity(p: ActivityFacts) {
    if (!p.processId || p.readonly !== true) return;
    set(p.processId, p.ended ? 'ended' : 'live');
    // Written from a WebSocket handler: flush so the header shows it now (flush-sync rule).
    flushSync();
  }

  function forget(processId: string) {
    states.delete(processId);
    clearHint(processId);
  }

  function refuseKey(processId: string) {
    if (!states.has(processId)) return;
    const t = timers.get(processId);
    if (t) clearTimeout(t);
    if (!hints.has(processId)) hints.set(processId, true);
    timers.set(processId, setTimeout(() => {
      timers.delete(processId);
      hints.delete(processId);
    }, READONLY_HINT_MS));
  }

  function clearHint(processId: string) {
    const t = timers.get(processId);
    if (t) clearTimeout(t);
    timers.delete(processId);
    hints.delete(processId);
  }

  return {
    /** `live`, `ended`, or undefined for every other terminal. */
    stateOf(processId: string | null | undefined): ReadonlyState | undefined {
      return processId ? states.get(processId) : undefined;
    },
    isReadonly(processId: string | null | undefined): boolean {
      return !!processId && states.has(processId);
    },
    /** A placement or restored tile that the daemon called read-only, before any activity arrived. */
    note(processId: string, ended = false) {
      set(processId, ended ? 'ended' : 'live');
    },
    /**
     * A key was refused: show the hint, and keep it up while keys keep coming. One hint per
     * terminal, never one per key — a held key would otherwise stack notices.
     */
    refuseKey,
    /**
     * The terminal's input gate (InlinePtyTerminal's onData): true when the data must go nowhere because
     * the terminal is read-only. `userTyped` — a key from a focused terminal, not xterm answering a query
     * in the feed — raises the hint.
     */
    swallowInput(processId: string, userTyped: boolean): boolean {
      if (!states.has(processId)) return false;
      if (userTyped) refuseKey(processId);
      return true;
    },
    hinting(processId: string | null | undefined): boolean {
      return !!processId && hints.has(processId);
    },
    applyActivity,
    forget,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<ActivityFacts>('process:activity', applyActivity),
        on<{ processId?: string }>('process:exited', (p) => p.processId && forget(p.processId))
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      for (const t of timers.values()) clearTimeout(t);
      timers.clear();
      hints.clear();
      states.clear();
    }
  };
}

export const readonlyTerminals = createReadonlyTerminals();
try {
  readonlyTerminals.start();
} catch (err) {
  // No message bus in this context (a unit test that stubs the module before its own state exists).
  // The store still works for `note`; only the daemon's live word is unavailable. Logged, not swallowed.
  // eslint-disable-next-line no-console
  console.warn('[readonly-terminals] could not subscribe to process:activity', err);
}
