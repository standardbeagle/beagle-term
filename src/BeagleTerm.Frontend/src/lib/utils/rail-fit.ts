/**
 * Which of the rail's program rows have one line and which have two. A row has its whole title on a second line as long
 * as every row fits the list's height. When they do not all fit, only as many as it takes go down to one line: the ones
 * idle longest first, then the ones that work, and the one that needs the user never.
 *
 * Pure: it is asked when rows come or go and when the window's height changes, never because a state did
 * (DesktopTree.svelte), so nothing moves while the list is being read.
 */

/** What a second line adds to a row (`.d2` in NodeRow.svelte). */
export const SECOND_LINE_PX = 17;

export interface FitRow {
  key: string;
  needs: boolean;
  /** When it went idle; undefined while it is doing something. */
  idleSince?: number;
}

/** The keys of the rows that get one line. `fullHeight` is the list's with a second line on every one of `rows`. */
export function oneLineRows(rows: readonly FitRow[], fullHeight: number, available: number): Set<string> {
  const over = fullHeight - available;
  if (over <= 0 || available <= 0) return new Set();
  const order = rows.map((r, i) => ({ ...r, i })).filter((r) => !r.needs)
    .sort((a, b) => (a.idleSince ?? Infinity) - (b.idleSince ?? Infinity) || b.i - a.i);
  return new Set(order.slice(0, Math.ceil(over / SECOND_LINE_PX)).map((r) => r.key));
}
