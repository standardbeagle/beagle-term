import { flushSync } from 'svelte';
import { inputMode } from '$lib/stores/input-mode.svelte';
import { VIRTUAL_MIN_ROWS, covers, keepInPlace, scrollParentOf, windowAround, windowFor, type RowWindow } from '../file-listing/row-window';

/** Which of a grid's rows are in the DOM. Called while its component starts, for the effects. */
export function createRowWindow<Row>(grid: {
  readonly visibleRows: Row[];
  /** Whether the rows may be windowed at all. */
  readonly windowed: boolean;
  readonly gridEl: HTMLElement | undefined;
}) {
  // A big table keeps only the rows near the viewport in the DOM, between two spacers sized at the measured row
  // height (row-window.ts, as the file listing does). 5,000 generic objects were 5,000 live subgrid rows that Svelte
  // walked on every streamed flush: seconds of long tasks before the prompt came back.
  const virtual = $derived(grid.windowed && grid.visibleRows.length > VIRTUAL_MIN_ROWS);
  let win = $state<RowWindow>({ start: 0, end: 160 });
  let rowH = $state(0);
  /** The input mode `rowH` was measured in: rows are taller for a finger. */
  let rowTouch = false;
  // Bound by the component, through the accessor below.
  let topSpacer = $state<HTMLDivElement>(undefined!);
  const winStart = $derived(virtual ? Math.min(win.start, grid.visibleRows.length) : 0);
  const winEnd = $derived(virtual ? Math.min(win.end, grid.visibleRows.length) : grid.visibleRows.length);
  const windowRows = $derived(virtual ? grid.visibleRows.slice(winStart, winEnd) : []);

  /** Moves the window to what the scroller shows, when it has scrolled past the rendered part. */
  function placeWindow() {
    if (!virtual || !topSpacer || !grid.gridEl) return;
    if (!rowH || rowTouch !== inputMode.touch) {
      const r = grid.gridEl.querySelector<HTMLElement>('.row[data-tree-row], .fallback-row');
      const h = r?.getBoundingClientRect().height ?? 0;
      if (r && h > 0) {
        rowTouch = inputMode.touch;
        // The spacer above is sized with it: without the scroll the view would land hundreds of rows away.
        if (rowH && h !== rowH) keepInPlace(r, () => flushSync(() => { rowH = h; }));
        else rowH = h;
      }
    }
    const scroller = scrollParentOf(grid.gridEl);
    const view = scroller ? scroller.getBoundingClientRect() : { top: 0, bottom: window.innerHeight };
    const total = grid.visibleRows.length;
    const wanted = windowFor(total, rowH, topSpacer.getBoundingClientRect().top, view.top, view.bottom);
    if (!covers(win, wanted, total)) win = wanted;
  }

  let placeQueued = false;
  function queuePlace() {
    if (placeQueued) return;
    placeQueued = true;
    requestAnimationFrame(() => { placeQueued = false; placeWindow(); });
  }

  $effect(() => {
    if (!virtual || !grid.gridEl) return;
    const scroller = scrollParentOf(grid.gridEl);
    const target: HTMLElement | Window = scroller ?? window;
    target.addEventListener('scroll', queuePlace, { passive: true });
    window.addEventListener('resize', queuePlace);
    queuePlace();
    return () => {
      target.removeEventListener('scroll', queuePlace);
      window.removeEventListener('resize', queuePlace);
    };
  });
  // The table grew (it streams) or a row expanded: the terminal may have followed it without a scroll event here.
  $effect(() => { if (virtual) { void grid.visibleRows; void inputMode.touch; queuePlace(); } });

  /** Moves the window to a row outside it, so that it can take the focus. */
  function reveal(idx: number) {
    if (idx >= 0 && (idx < winStart || idx >= winEnd)) {
      win = windowAround(idx, grid.visibleRows.length);
      flushSync();
    }
  }

  return {
    get virtual() { return virtual; },
    get windowRows() { return windowRows; },
    /** The heights of the spacers that stand for the rows above and below. */
    get above() { return winStart * (rowH || 22); },
    get below() { return (grid.visibleRows.length - winEnd) * (rowH || 22); },
    get topSpacer() { return topSpacer; },
    set topSpacer(el) { topSpacer = el; },
    reveal
  };
}
