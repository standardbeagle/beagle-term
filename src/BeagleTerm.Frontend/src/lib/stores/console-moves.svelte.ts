/**
 * The CLI's move trail (docs/features/cli.md, Decision 4): an item the CLI started that was moved out of its list (a
 * pane, the dock, another desktop) leaves a stub where it was, its row stays in the live list, and `Undo` is offered (in the pane's corner)
 * for 10 s (`Ctrl+Alt+Z`). The desktop owner's daemon holds the records (`desktop:recordConsoleMove`); this keeps
 * the window's copy and the undo offer.
 */
import { SvelteMap } from 'svelte/reactivity';
import { tryRequest } from './rpc';

export interface MoveStub {
  daemonProcessId: string;
  consoleId: string;
  executionId?: string;
  name: string;
  hostKey?: string;
  seq?: number;
  /** Where it is now: `pane`, `dock`, `desktop` (with its desktop). */
  place: { kind: string; desktopId?: string; desktopName?: string };
  endedAt?: number;
}

export const UNDO_MS = 10_000;

interface UndoOffer {
  stub: MoveStub;
  undo: () => void;
  until: number;
}

function createConsoleMoves() {
  const stubs = new SvelteMap<string, MoveStub>();
  let offer = $state<UndoOffer | null>(null);
  let offerTimer: ReturnType<typeof setTimeout> | null = null;

  function clearOffer(): void {
    if (offerTimer) clearTimeout(offerTimer);
    offerTimer = null;
    offer = null;
  }

  return {
    /** The stubs of one CLI, in its order. */
    of(consoleId: string): MoveStub[] {
      return [...stubs.values()].filter((s) => s.consoleId === consoleId)
        .sort((a, b) => (a.seq ?? Number.MAX_SAFE_INTEGER) - (b.seq ?? Number.MAX_SAFE_INTEGER));
    },

    get undoOffer(): UndoOffer | null {
      return offer;
    },

    /**
     * Records a move: the stub is drawn at once and the daemon is told. `undo` is what the offer's Undo (and
     * `Ctrl+Alt+Z` within 10 s) does.
     */
    record(stub: MoveStub, undo: () => void): void {
      stubs.set(stub.daemonProcessId, stub);
      void tryRequest('desktop:recordConsoleMove', {
        daemonProcessId: stub.daemonProcessId,
        consoleId: stub.consoleId,
        ...(stub.executionId ? { executionId: stub.executionId } : {}),
        ...(stub.hostKey ? { hostKey: stub.hostKey } : {}),
        ...(stub.seq ? { seq: stub.seq } : {}),
        name: stub.name,
        place: { kind: stub.place.kind, ...(stub.place.desktopId ? { desktopId: stub.place.desktopId } : {}) }
      });
      clearOffer();
      offer = { stub, undo, until: Date.now() + UNDO_MS };
      offerTimer = setTimeout(clearOffer, UNDO_MS);
    },

    /** `Ctrl+Alt+Z`: undoes the last move while its offer stands. False when there is none. */
    undoLast(): boolean {
      if (!offer || Date.now() > offer.until) return false;
      const { undo } = offer;
      clearOffer();
      undo();
      return true;
    },

    dismissOffer: clearOffer,

    /** The records the daemon kept (a reload, a second window): drawn as stubs, no undo offered. */
    restore(records: MoveStub[]): void {
      for (const r of records) if (!stubs.has(r.daemonProcessId)) stubs.set(r.daemonProcessId, r);
    },

    /** The item came back (Bring back, Undo) or the user dismissed its ended stub: the record goes. */
    forget(daemonProcessId: string): void {
      const stub = stubs.get(daemonProcessId);
      stubs.delete(daemonProcessId);
      if (stub) void tryRequest('desktop:forgetConsoleMove', { daemonProcessId, consoleId: stub.consoleId });
    },

    /** The item ended where it went: its stub says so and stays until dismissed. */
    ended(daemonProcessId: string): void {
      const stub = stubs.get(daemonProcessId);
      if (!stub || stub.endedAt) return;
      stubs.set(daemonProcessId, { ...stub, endedAt: Date.now() });
      void tryRequest('desktop:endConsoleMove', { daemonProcessId, consoleId: stub.consoleId, how: 'exited' });
    },

    _reset(): void {
      stubs.clear();
      clearOffer();
    }
  };
}

export const consoleMoves = createConsoleMoves();
