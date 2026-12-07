/**
 * Swipe a row sideways to clear it (`InboxItem.svelte`). Every swipeable row also has a visible Dismiss button: a
 * swipe is the shortcut, never the only way.
 *
 * Android's back gesture is a swipe in from either screen edge, so a swipe that STARTS in an edge band is left to
 * the system and never becomes a dismiss. The row carries `touch-action: pan-y`: a vertical drag is the browser's
 * scroll (it cancels the pointer, and the row springs back), a horizontal one is ours.
 *
 * Styles go through the CSSOM (the web host's CSP refuses style attributes from markup).
 */

/** Android's back-gesture band is about 20-24dp from each edge; a little more, to be safe. */
export const EDGE_PX = 32;
/** How far a finger moves before the drag is read as sideways or not. */
export const SLOP_PX = 10;
/** A swipe past this share of the row's width, or this many px, clears it. */
export const DISMISS_FRACTION = 0.35;
export const DISMISS_MIN_PX = 96;

/** Whether a drag that starts at `x` may become a swipe (not in an edge band the system's back gesture owns). */
export const swipeMayStart = (x: number, viewportWidth: number): boolean => x > EDGE_PX && x < viewportWidth - EDGE_PX;

export type DragAxis = 'pending' | 'x' | 'y';

/** Which way a drag is going, once it has moved past the slop. */
export function dragAxis(dx: number, dy: number): DragAxis {
  if (Math.hypot(dx, dy) < SLOP_PX) return 'pending';
  return Math.abs(dx) > Math.abs(dy) * 1.5 ? 'x' : 'y';
}

/** Whether a sideways drag released at `dx` clears a row `width` px wide. */
export const swipeDismisses = (dx: number, width: number): boolean =>
  Math.abs(dx) >= Math.min(DISMISS_MIN_PX, Math.max(1, width) * DISMISS_FRACTION) && Math.abs(dx) >= SLOP_PX;

export interface SwipeOptions {
  enabled: boolean;
  onDismiss: () => void;
}

/** Svelte action: drag the row sideways; released far enough, `onDismiss`, else it springs back. */
export function swipeToDismiss(node: HTMLElement, options: SwipeOptions) {
  let opts = options;
  let drag: { id: number; x: number; y: number; axis: DragAxis } | null = null;

  const reset = () => {
    node.style.transform = '';
    node.style.opacity = '';
    node.style.transition = '';
    drag = null;
  };
  const down = (e: PointerEvent) => {
    if (!opts.enabled || drag || (e.pointerType === 'mouse' && e.button !== 0)) return;
    if (!swipeMayStart(e.clientX, window.innerWidth)) return;
    // Not from a control inside the row: a button, a text box, a link keeps its own gesture.
    if ((e.target as Element | null)?.closest?.('button, a, input, textarea, select, [role="radio"], [role="checkbox"]')) return;
    drag = { id: e.pointerId, x: e.clientX, y: e.clientY, axis: 'pending' };
  };
  const move = (e: PointerEvent) => {
    if (!drag || e.pointerId !== drag.id) return;
    const dx = e.clientX - drag.x;
    if (drag.axis === 'pending') drag.axis = dragAxis(dx, e.clientY - drag.y);
    if (drag.axis === 'y') return reset();
    if (drag.axis !== 'x') return;
    node.style.transition = 'none';
    node.style.transform = `translateX(${dx}px)`;
    node.style.opacity = String(Math.max(0.3, 1 - Math.abs(dx) / Math.max(1, node.offsetWidth)));
  };
  const up = (e: PointerEvent) => {
    if (!drag || e.pointerId !== drag.id) return;
    const dx = e.clientX - drag.x;
    const swiped = drag.axis === 'x' && swipeDismisses(dx, node.offsetWidth);
    reset();
    if (swiped) opts.onDismiss();
  };

  node.addEventListener('pointerdown', down);
  node.addEventListener('pointermove', move);
  node.addEventListener('pointerup', up);
  node.addEventListener('pointercancel', reset);
  return {
    update(next: SwipeOptions) {
      opts = next;
      if (!next.enabled) reset();
    },
    destroy() {
      node.removeEventListener('pointerdown', down);
      node.removeEventListener('pointermove', move);
      node.removeEventListener('pointerup', up);
      node.removeEventListener('pointercancel', reset);
    }
  };
}
