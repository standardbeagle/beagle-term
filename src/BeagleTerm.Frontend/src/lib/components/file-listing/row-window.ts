/**
 * Windowed rendering for a big listing: which rows to keep in the DOM, given where the scroller's viewport is.
 *
 * A 10,000-row `ls` kept 10,000 live rows — each a dozen elements and their effects — and Svelte walked all of
 * them on every flush while the listing streamed: most of the page's main-thread time. Past
 * `VIRTUAL_MIN_ROWS` the long view renders the rows near the viewport between two spacers sized at the measured
 * row height, so the scroll height (and the terminal's follow-the-bottom) is what the whole listing would be.
 */

/** Below this a listing renders every row (grown in chunks), exactly as before: find-in-page sees them all. */
export const VIRTUAL_MIN_ROWS = 1000;
/** Rows kept beyond each edge of the viewport, so a scroll of a screen or two never shows a gap. */
export const OVERSCAN_ROWS = 80;

export interface RowWindow {
  start: number;
  end: number;
}

/**
 * The rows `[start, end)` to render. `rowsTop` is where row 0 is (viewport coordinates, as the viewport's own
 * `viewTop` / `viewBottom` are), `rowH` the height of one row.
 */
export function windowFor(
  total: number, rowH: number, rowsTop: number, viewTop: number, viewBottom: number, overscan = OVERSCAN_ROWS
): RowWindow {
  if (total <= 0 || rowH <= 0) return { start: 0, end: Math.min(total, overscan * 2) };
  const first = Math.floor((viewTop - rowsTop) / rowH);
  const last = Math.ceil((viewBottom - rowsTop) / rowH);
  const start = Math.max(0, Math.min(total, first - overscan));
  const end = Math.max(start, Math.min(total, last + overscan));
  return { start, end };
}

/**
 * Whether `current` still covers what is on screen. The window moves only when the viewport has reached past
 * its rendered part, so a scroll re-renders once every `overscan` rows instead of on every pixel. A window that
 * no longer fits the listing (it shrank) is never kept.
 */
export function covers(current: RowWindow, wanted: RowWindow, total: number, overscan = OVERSCAN_ROWS): boolean {
  if (current.end > total) return false;
  const visibleStart = Math.min(total, wanted.start + (wanted.start > 0 ? overscan : 0));
  const visibleEnd = Math.max(visibleStart, wanted.end - (wanted.end < total ? overscan : 0));
  return current.start <= visibleStart && current.end >= visibleEnd;
}

/** The window that shows row `index`, for keyboard focus moving to a row that is not rendered. */
export function windowAround(index: number, total: number, overscan = OVERSCAN_ROWS): RowWindow {
  const start = Math.max(0, Math.min(index - overscan, total - 2 * overscan));
  return { start, end: Math.min(total, Math.max(index + 1, start + 2 * overscan)) };
}

/** Applies a change that moves `row` (the space above it grows) and scrolls by as much, so what the user sees stays put. */
export function keepInPlace(row: HTMLElement, apply: () => void): void {
  const before = row.getBoundingClientRect().top;
  apply();
  const moved = row.getBoundingClientRect().top - before;
  if (moved) (scrollParentOf(row) ?? window).scrollBy({ top: moved, behavior: 'instant' });
}

/** The nearest ancestor that scrolls vertically (the terminal's output), or null for the page itself. */
export function scrollParentOf(el: HTMLElement | null): HTMLElement | null {
  for (let p = el?.parentElement ?? null; p; p = p.parentElement) {
    const oy = getComputedStyle(p).overflowY;
    if (oy === 'auto' || oy === 'scroll' || oy === 'overlay') return p;
  }
  return null;
}
