/**
 * Pull down at the top of a list to refresh it (the installed PWA has no reload button). The list carries
 * `overscroll-behavior-y: contain`, so the browser's own overscroll gesture does not fight this one; listeners are
 * passive — a pull never blocks a scroll — and a pull only starts when the list is scrolled to its top.
 *
 * Styles go through the CSSOM (the web host's CSP refuses style attributes from markup).
 */

/** How far (CSS px, after resistance) a pull must go before release refreshes. */
export const PULL_TRIGGER_PX = 64;
/** The most the indicator moves. */
export const PULL_MAX_PX = 96;
/** Finger travel → indicator travel: the pull feels heavier the further it goes. */
export const PULL_RESISTANCE = 0.5;

export type PullPhase = 'idle' | 'pulling' | 'armed';

/** The indicator's travel for a finger that moved `dy` px down from where the pull began. */
export const pullDistance = (dy: number): number => Math.max(0, Math.min(PULL_MAX_PX, dy * PULL_RESISTANCE));

export const pullPhase = (distance: number): PullPhase =>
  distance <= 0 ? 'idle' : distance >= PULL_TRIGGER_PX ? 'armed' : 'pulling';

export interface PullOptions {
  /** Refreshes; the indicator shows "Refreshing…" until it settles. */
  onRefresh: () => Promise<unknown>;
  /** Told how far the pull is and what releasing would do, for the indicator. */
  onPull: (distance: number, phase: PullPhase | 'refreshing') => void;
}

/** Svelte action on the scrolling list. */
export function pullToRefresh(node: HTMLElement, options: PullOptions) {
  let opts = options;
  let startY: number | null = null;
  let distance = 0;
  let busy = false;

  /** The finger is on a box inside the list that is itself scrolled down: the drag scrolls that box back. */
  const insideScrolled = (target: EventTarget | null) => {
    for (let el = target instanceof Element ? target : null; el && el !== node; el = el.parentElement) {
      if (el.scrollTop > 0) return true;
    }
    return false;
  };

  const start = (e: TouchEvent) => {
    if (busy || e.touches.length !== 1 || node.scrollTop > 0 || insideScrolled(e.target)) return;
    startY = e.touches[0].clientY;
    distance = 0;
  };
  const move = (e: TouchEvent) => {
    if (startY === null) return;
    if (e.touches.length !== 1 || node.scrollTop > 0) return cancel();
    distance = pullDistance(e.touches[0].clientY - startY);
    opts.onPull(distance, pullPhase(distance));
  };
  const end = () => {
    if (startY === null) return;
    const armed = pullPhase(distance) === 'armed';
    startY = null;
    distance = 0;
    if (!armed) return opts.onPull(0, 'idle');
    busy = true;
    opts.onPull(PULL_TRIGGER_PX, 'refreshing');
    void opts.onRefresh().finally(() => {
      busy = false;
      opts.onPull(0, 'idle');
    });
  };
  const cancel = () => {
    if (startY === null) return;
    startY = null;
    distance = 0;
    opts.onPull(0, 'idle');
  };

  node.addEventListener('touchstart', start, { passive: true });
  node.addEventListener('touchmove', move, { passive: true });
  node.addEventListener('touchend', end, { passive: true });
  node.addEventListener('touchcancel', cancel, { passive: true });
  return {
    update(next: PullOptions) {
      opts = next;
    },
    destroy() {
      node.removeEventListener('touchstart', start);
      node.removeEventListener('touchmove', move);
      node.removeEventListener('touchend', end);
      node.removeEventListener('touchcancel', cancel);
    }
  };
}
