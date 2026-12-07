/**
 * The gesture every drag in the app's lists starts with, written once: `SortableList` and the
 * rail's desktop tree both use it, so a row is picked up the same way everywhere.
 *
 * - Mouse or pen: the drag starts once the pointer has moved `DRAG_SLOP_PX`, so a click that
 *   wobbles a pixel is still a click.
 * - Touch: the drag starts after a `TOUCH_HOLD_MS` hold; moving `TOUCH_CANCEL_PX` first is a swipe,
 *   and the press is let go so the list scrolls. Once a touch drag has started the page does not
 *   scroll under it, and the long-press menu does not open over it.
 * - `immediate` (a drag handle): the drag starts on the press itself.
 * - A press on a control inside the row (`ignore`) is never a drag start.
 * - The click that ends a drag is swallowed: releasing a row is not clicking it.
 * - Esc ends a drag (or a pending press) without committing: nothing moves.
 *
 * Pure DOM plumbing; what a move MEANS (a new order, a drop target) is the caller's.
 */

export const DRAG_SLOP_PX = 5;
export const TOUCH_HOLD_MS = 280;
export const TOUCH_CANCEL_PX = 10;
/** How long a dropped row animates home; callers clear their "settling" mark after it. */
export const SETTLE_MS = 220;
/** Controls whose press is theirs, never a drag start. */
export const DRAG_INTERACTIVE = 'button, a, input, textarea, select, [contenteditable="true"], .xterm';

export interface PointerDragOptions {
  /** Takes the pointer capture while dragging. */
  el: HTMLElement;
  /** Start on the press itself (a drag handle) instead of after slop or a touch hold. */
  immediate?: boolean;
  /** Presses whose target is inside one of these are not drag starts (default `DRAG_INTERACTIVE`). */
  ignore?: string;
  /** The drag has started (slop passed, hold elapsed, or immediately). */
  onStart: () => void;
  /** A pointer move while dragging. */
  onMove: (ev: PointerEvent) => void;
  /** Released (`commit`), cancelled, or ended by the returned function (not committed). */
  onEnd: (commit: boolean) => void;
}

/**
 * Follows one press. Returns the function that abandons it (without committing), or null when
 * the press is not a drag start at all (a secondary button, a control inside the row).
 * `onEnd` is called only for a press that became a drag.
 */
export function startPointerDrag(e: PointerEvent, o: PointerDragOptions): (() => void) | null {
  if (e.button > 0) return null;
  const ignore = o.ignore ?? DRAG_INTERACTIVE;
  if (!o.immediate && ignore && (e.target as Element | null)?.closest?.(ignore)) return null;
  if (o.immediate) e.preventDefault();

  const startX = e.clientX;
  const startY = e.clientY;
  const pointerId = e.pointerId;
  const touch = e.pointerType === 'touch';
  const touchHold = touch && !o.immediate;
  let started = false;
  let done = false;
  let holdTimer: ReturnType<typeof setTimeout> | null = null;

  // Once a touch drag is under way the finger moves the row, not the page.
  const blockScroll = (te: TouchEvent) => { if (te.cancelable) te.preventDefault(); };
  const blockMenu = (ce: Event) => { ce.preventDefault(); ce.stopPropagation(); };
  const swallowClick = (ce: Event) => { ce.stopPropagation(); ce.preventDefault(); };

  const begin = () => {
    started = true;
    try { o.el.setPointerCapture(pointerId); } catch { /* the pointer is already gone */ }
    if (touch) {
      window.addEventListener('touchmove', blockScroll, { passive: false });
      window.addEventListener('contextmenu', blockMenu, { capture: true });
    }
    navigator.vibrate?.(8);
    o.onStart();
  };

  const onMove = (ev: PointerEvent) => {
    if (ev.pointerId !== pointerId) return;
    if (!started) {
      const moved = Math.hypot(ev.clientX - startX, ev.clientY - startY);
      if (touchHold) {
        if (moved > TOUCH_CANCEL_PX) finish(false); // a swipe: let the list scroll
        return;
      }
      if (moved < DRAG_SLOP_PX) return;
      begin();
    }
    ev.preventDefault();
    o.onMove(ev);
  };

  const finish = (commit: boolean) => {
    if (done) return;
    done = true;
    if (holdTimer) clearTimeout(holdTimer);
    window.removeEventListener('pointermove', onMove);
    window.removeEventListener('pointerup', onUp);
    window.removeEventListener('pointercancel', onCancel);
    window.removeEventListener('keydown', onKey, { capture: true });
    if (!started) return;
    window.removeEventListener('touchmove', blockScroll);
    // The menu a long press raises comes after the release; give it the same tick as the click.
    setTimeout(() => window.removeEventListener('contextmenu', blockMenu, { capture: true }), 0);
    // The click that ends a drag is not a click on the row — nor on whatever row it was dropped
    // over, which is where it lands when the pointer was not captured.
    window.addEventListener('click', swallowClick, { capture: true, once: true });
    setTimeout(() => window.removeEventListener('click', swallowClick, { capture: true }), 0);
    o.onEnd(commit);
  };
  const onKey = (ke: KeyboardEvent) => {
    if (ke.key !== 'Escape') return;
    // The Esc that cancels a drag is the drag's: it must not also close a dialog or leave the dock.
    if (started) { ke.preventDefault(); ke.stopPropagation(); }
    finish(false);
  };
  const onUp = (ev: PointerEvent) => { if (ev.pointerId === pointerId) finish(true); };
  const onCancel = (ev: PointerEvent) => { if (ev.pointerId === pointerId) finish(false); };

  window.addEventListener('pointermove', onMove, { passive: false });
  window.addEventListener('pointerup', onUp);
  window.addEventListener('pointercancel', onCancel);
  window.addEventListener('keydown', onKey, { capture: true });
  if (o.immediate) begin();
  else if (touchHold) holdTimer = setTimeout(() => { holdTimer = null; begin(); }, TOUCH_HOLD_MS);
  return () => finish(false);
}
