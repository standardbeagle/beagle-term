/**
 * Bringing a CLI forward from the rail shows its LATEST output (the bottom of its scroller, and the
 * bottom of every inline xterm inside it), once, on that act — never continuously.
 *
 * The click lands before the panel is laid out: `openNode` switches the desktop and the foreground
 * process, and the scroller is `display: none` (another desktop) or shows another process's blocks
 * until Svelte flushes and the browser lays it out. A scroll done in the click handler scrolls the
 * wrong thing or nothing. So the reveal waits two frames (the flush, then layout), scrolls, and
 * keeps the bottom through the size changes that follow for a short window (a block's xterm fits
 * itself, a shelf appears) — and stops at once if the user scrolls, clicks or types there.
 *
 * The request is a plain event, not state: it means "now", and a Terminal mounted later must not
 * act on a click it never saw.
 */

/** How long after a reveal a size change still re-pins the bottom. */
export const REVEAL_SETTLE_MS = 800;

// --- Inline xterms -------------------------------------------------------------------------------

const xtermBottoms = new Map<HTMLElement, () => void>();

/**
 * Register an xterm's "scroll to bottom" under the element it is mounted in, so a reveal of the
 * scroller holding it can reach it. Returns the unregister, which the terminal's dispose must call.
 */
export function registerXtermBottom(container: HTMLElement, scrollToBottom: () => void): () => void {
  xtermBottoms.set(container, scrollToBottom);
  return () => {
    if (xtermBottoms.get(container) === scrollToBottom) xtermBottoms.delete(container);
  };
}

/** The scroller to its bottom, and every registered xterm inside it to its own. */
export function scrollToLatest(scroller: HTMLElement): void {
  scroller.scrollTop = scroller.scrollHeight;
  for (const [el, bottom] of xtermBottoms) {
    if (scroller.contains(el)) {
      try { bottom(); } catch { /* a terminal mid-dispose: nothing to scroll */ }
    }
  }
}

/**
 * One block's latest output: its own xterm to the bottom and the block's end into view, so a question asked by a
 * terminal higher up is on screen, not the end of the console under it. False when the block is not in the scroller.
 */
export function scrollToBlock(scroller: HTMLElement, executionId: string): boolean {
  const block = Array.from(scroller.querySelectorAll<HTMLElement>('[data-execution-id]'))
    .find((el) => el.getAttribute('data-execution-id') === executionId);
  if (!block) return false;
  for (const [el, bottom] of xtermBottoms) {
    if (block.contains(el)) {
      try { bottom(); } catch { /* a terminal mid-dispose: nothing to scroll */ }
    }
  }
  block.scrollIntoView({ block: 'end' });
  return true;
}

// --- The request -----------------------------------------------------------------------------------

/** `executionId`: the block to show the end of, where the console holds more than one terminal. */
export interface RevealRequest { desktopId: string; processId: string; executionId?: string }

const listeners = new Set<(r: RevealRequest) => void>();

/** Ask the Terminal showing `processId` on `desktopId` to reveal its latest output. */
export function requestRevealLatest(desktopId: string, processId: string, executionId?: string): void {
  const r: RevealRequest = { desktopId, processId, ...(executionId ? { executionId } : {}) };
  for (const fn of listeners) fn(r);
}

/** A Terminal listens for reveal requests; returns the unsubscribe. */
export function onRevealLatest(fn: (r: RevealRequest) => void): () => void {
  listeners.add(fn);
  return () => { listeners.delete(fn); };
}

// --- After layout ----------------------------------------------------------------------------------

export interface RevealDeps {
  raf: (cb: () => void) => unknown;
  setTimeout: (cb: () => void, ms: number) => unknown;
  clearTimeout: (handle: unknown) => void;
  /** Absent where there is none (tests, very old engines): the two-frame scroll still happens. */
  ResizeObserver?: new (cb: () => void) => { observe(el: Element): void; disconnect(): void };
}

const browserDeps = (): RevealDeps => ({
  raf: (cb) => requestAnimationFrame(() => cb()),
  setTimeout: (cb, ms) => setTimeout(cb, ms),
  clearTimeout: (h) => clearTimeout(h as ReturnType<typeof setTimeout>),
  ResizeObserver: typeof ResizeObserver === 'undefined' ? undefined : ResizeObserver
});

/** What a user does that means "I am looking at something else now": the reveal stops for it. */
const USER_INTENT = ['wheel', 'pointerdown', 'keydown', 'touchstart'] as const;

/**
 * Scroll the scroller `getScroller` names to its latest output once layout has settled: after the
 * next two frames, and again on each size change of the scroller or its blocks within
 * `settleMs`. Stops early on user intent in the scroller. `onRevealed` is told each scroller it
 * pinned (the caller resumes following there). With `executionId`, that block's end is brought into
 * view instead, and `onRevealed` is told only if the block is not there. Returns a cancel.
 */
export function revealLatestAfterLayout(
  getScroller: () => HTMLElement | null | undefined,
  onRevealed: (scroller: HTMLElement) => void = () => {},
  settleMs = REVEAL_SETTLE_MS,
  deps: RevealDeps = browserDeps(),
  executionId?: string
): () => void {
  let done = false;
  let observer: { disconnect(): void } | null = null;
  let timer: unknown = null;
  let watched: HTMLElement | null = null;

  const stop = () => {
    if (done) return;
    done = true;
    observer?.disconnect();
    if (timer !== null) deps.clearTimeout(timer);
    if (watched) for (const t of USER_INTENT) watched.removeEventListener(t, stop);
  };

  const pin = () => {
    if (done) return;
    const scroller = getScroller();
    if (!scroller) return;
    if (executionId && scrollToBlock(scroller, executionId)) return;
    scrollToLatest(scroller);
    onRevealed(scroller);
  };

  deps.raf(() => deps.raf(() => {
    if (done) return;
    const scroller = getScroller();
    if (!scroller) { stop(); return; }
    pin();
    watched = scroller;
    for (const t of USER_INTENT) scroller.addEventListener(t, stop, { passive: true });
    if (deps.ResizeObserver) {
      const ro = new deps.ResizeObserver(pin);
      ro.observe(scroller);
      for (const child of Array.from(scroller.children)) ro.observe(child);
      observer = ro;
    }
    timer = deps.setTimeout(stop, settleMs);
  }));

  return stop;
}
