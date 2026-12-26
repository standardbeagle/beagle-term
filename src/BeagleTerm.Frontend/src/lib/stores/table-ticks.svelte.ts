/**
 * The rows the user has ticked in a table a program waits for (docs/features/tbl.md), by the wait's id. Held here and
 * not in the card, so a table moved to another pane, or put back as a tab, keeps its ticks. A new wait starts empty.
 */
import { SvelteMap } from 'svelte/reactivity';

/** Waits remembered at once: a desktop shows a handful, and an ended one is of no use. */
const MAX_WAITS = 64;
const NONE: ReadonlySet<string> = new Set();

function createTableTicks() {
  const byPick = new SvelteMap<string, ReadonlySet<string>>();

  function put(pickId: string, rows: ReadonlySet<string>) {
    byPick.delete(pickId);
    byPick.set(pickId, rows);
    for (const old of [...byPick.keys()].slice(0, -MAX_WAITS)) byPick.delete(old);
  }

  return {
    of: (pickId: string): ReadonlySet<string> => byPick.get(pickId) ?? NONE,
    /** Ticks or unticks rows. */
    set(pickId: string, rows: readonly string[], ticked: boolean): void {
      const next = new Set(byPick.get(pickId) ?? NONE);
      for (const r of rows) if (ticked) next.add(r); else next.delete(r);
      put(pickId, next);
    },
    /** Test seam. */
    reset: () => byPick.clear()
  };
}

export const tableTicks = createTableTicks();
