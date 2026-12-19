/**
 * A details card held open by hover intent (`hover-intent.ts`) over one anchor element: the open
 * flag, the anchor's rect measured when it opens, an id for `aria-describedby`, and the activity
 * clock held while it is open so its durations tick. The dock card and the Sessions rail row share
 * it, so they open, close and travel onto the card the same way.
 *
 * Call it during component initialisation (it registers effects). Transient view state on purpose:
 * a hover does not survive a desktop switch.
 */
import { createHoverIntent, type HoverSource } from './hover-intent';
import { activityClock } from '$lib/stores/activity-clock.svelte';

export interface HoverCard {
  readonly open: boolean;
  readonly anchor: { top: number; left: number; right: number; bottom: number };
  readonly id: string;
  enter(source: HoverSource): void;
  /**
   * The pointer is over the anchor. Counts only once the pointer has MOVED there: a card that appears
   * under a still pointer (docking from a header's button puts it just there) was not pointed at, and
   * its details opened over the terminal beside it, on top of that terminal's own buttons.
   */
  pointerEnter(e: PointerEvent): void;
  leave(source: HoverSource): void;
  cancel(): void;
}

/** Where the pointer last really was. A browser's enter for an element that moved under it repeats this. */
let pointerAt: { x: number; y: number } | null = null;
// From the start, not from the first card: the first card of a window can be the one that appears under the
// pointer, and then nothing would have seen where the pointer was.
if (typeof window !== 'undefined') {
  const note = (e: PointerEvent) => { pointerAt = { x: e.clientX, y: e.clientY }; };
  // Enter comes before the move that caused it, so at an enter this still holds the place before.
  window.addEventListener('pointermove', note, { capture: true, passive: true });
  window.addEventListener('pointerdown', note, { capture: true, passive: true });
}

/** The same place: a press and a browser's own enter round the fractions a move carries. */
const still = (at: { x: number; y: number }, e: PointerEvent) =>
  Math.abs(at.x - e.clientX) <= 1 && Math.abs(at.y - e.clientY) <= 1;

export function createHoverCard(anchorEl: () => HTMLElement | undefined, prefix = 'dock-hover'): HoverCard {
  let open = $state(false);
  let anchor = $state({ top: 0, left: 0, right: 0, bottom: 0 });
  const id = `${prefix}-${Math.random().toString(36).slice(2, 10)}`;
  const intent = createHoverIntent({
    onChange: (next) => {
      const el = anchorEl();
      if (next && el) {
        const r = el.getBoundingClientRect();
        anchor = { top: r.top, left: r.left, right: r.right, bottom: r.bottom };
      }
      open = next;
    }
  });
  /** Waiting for the pointer to move on the anchor it has not moved onto. */
  let stopWaiting: (() => void) | null = null;
  function forgetWait() {
    stopWaiting?.();
    stopWaiting = null;
  }
  function pointerEnter(e: PointerEvent) {
    if (e.pointerType === 'touch') return;
    forgetWait();
    const el = anchorEl();
    const at = pointerAt;
    if (!el || !at || !still(at, e)) { intent.enter('anchor'); return; }
    const moved = (m: PointerEvent) => {
      if (still(at, m)) return;
      forgetWait();
      intent.enter('anchor');
    };
    el.addEventListener('pointermove', moved);
    stopWaiting = () => el.removeEventListener('pointermove', moved);
  }
  $effect(() => () => { forgetWait(); intent.dispose(); });
  $effect(() => {
    if (!open) return;
    return activityClock.acquire();
  });
  return {
    get open() { return open; },
    get anchor() { return anchor; },
    id,
    enter: (s) => intent.enter(s),
    pointerEnter,
    leave: (s) => { if (s === 'anchor') forgetWait(); intent.leave(s); },
    cancel: () => { forgetWait(); intent.cancel(); }
  };
}
