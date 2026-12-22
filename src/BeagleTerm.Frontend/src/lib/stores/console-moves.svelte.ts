/**
 * The CLI's move trail (docs/features/cli.md, Decision 4): an item the CLI started that was moved out of its list (a
 * pane, the dock, another desktop) stays in the console's live list, saying where it is, while it runs, and `Undo` is
 * offered (in the pane's corner) for 10 s (`Ctrl+Alt+Z`). It draws nothing in the output, and an item that ends is
 * gone from the list by itself. The desktop owner's daemon holds the records (`desktop:recordConsoleMove`); this keeps
 * the window's copy and the undo offer.
 */
import { untrack } from 'svelte';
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

  function tellDaemon(stub: MoveStub): void {
    void tryRequest('desktop:recordConsoleMove', {
      daemonProcessId: stub.daemonProcessId,
      consoleId: stub.consoleId,
      ...(stub.executionId ? { executionId: stub.executionId } : {}),
      ...(stub.hostKey ? { hostKey: stub.hostKey } : {}),
      ...(stub.seq ? { seq: stub.seq } : {}),
      name: stub.name,
      place: { kind: stub.place.kind, ...(stub.place.desktopId ? { desktopId: stub.place.desktopId } : {}) }
    });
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
     * Records a move: the item is listed at once and the daemon is told. `undo` is what the offer's Undo (and
     * `Ctrl+Alt+Z` within 10 s) does.
     */
    record(stub: MoveStub, undo: () => void): void {
      stubs.set(stub.daemonProcessId, stub);
      tellDaemon(stub);
      clearOffer();
      offer = { stub, undo, until: Date.now() + UNDO_MS };
      offerTimer = setTimeout(clearOffer, UNDO_MS);
    },

    /**
     * The item is on another desktop than its record says (it was moved again there): the record follows, so it still
     * names the right desktop once that one is closed. No undo of its own.
     */
    follow(daemonProcessId: string, desktopId: string, desktopName?: string): void {
      const stub = stubs.get(daemonProcessId);
      if (!stub || (stub.place.kind === 'desktop' && stub.place.desktopId === desktopId)) return;
      const next: MoveStub = { ...stub, place: { kind: 'desktop', desktopId, ...(desktopName ? { desktopName } : {}) } };
      stubs.set(daemonProcessId, next);
      tellDaemon(next);
    },

    /** Every record follows its item while this window can see it on a desktop other than its console's (App.svelte). */
    followTerminals(
      desktops: readonly { id: string; name: string; processes: readonly { id: string }[] }[],
      locate: (daemonProcessId: string) => { desktopId: string } | undefined
    ): void {
      for (const stub of stubs.values()) {
        const on = locate(stub.daemonProcessId)?.desktopId;
        const desktop = on ? desktops.find((d) => d.id === on) : undefined;
        if (!desktop || desktop.processes.some((p) => p.id === stub.consoleId)) continue;
        untrack(() => this.follow(stub.daemonProcessId, desktop.id, desktop.name));
      }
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

    /** The records the daemon kept (a reload, a second window): listed, no undo offered. */
    restore(records: MoveStub[]): void {
      for (const r of records) if (!stubs.has(r.daemonProcessId)) stubs.set(r.daemonProcessId, r);
    },

    /** The item came back (Bring back, Undo), or it ended: the record goes. */
    forget(daemonProcessId: string): void {
      const stub = stubs.get(daemonProcessId);
      stubs.delete(daemonProcessId);
      if (stub) void tryRequest('desktop:forgetConsoleMove', { daemonProcessId, consoleId: stub.consoleId });
    },

    /** The item ended where it went: only running work is listed, so its record goes, here and on the daemon. */
    ended(daemonProcessId: string): void {
      if (offer?.stub.daemonProcessId === daemonProcessId) clearOffer();
      this.forget(daemonProcessId);
    },

    _reset(): void {
      stubs.clear();
      clearOffer();
    }
  };
}

export const consoleMoves = createConsoleMoves();
