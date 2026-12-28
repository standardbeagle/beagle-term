/**
 * One swipe gesture for panels that page: left for the next one, right for the previous, up for the
 * panel's own "away" (a notice: dismiss; a question: skip — never an answer). The phone's Needs you
 * list uses it (`mobile/components/InboxSection.svelte`), and so do an agent's pinned notes
 * (`AgentCarousel.svelte`: left / right between cards).
 *
 * Pointer Events, touch and pen only (a mouse drag is text selection). Intent is read once the finger
 * has moved past a slop: mostly sideways is ours, mostly vertical is the page's scroll — the node
 * carries `touch-action: pan-y`, so the browser keeps vertical scrolling and a long panel scrolls as
 * it always did. An upward swipe is ours only when it is a flick AND the page did not scroll under it:
 * a flick that scrolled the list was a scroll. (The browser cancels the pointer once it pans, so the
 * upward flick is read from the touch's own start and end, which it does not cancel.) On a long list
 * that means an upward flick on the body of a card scrolls; the card's grip (`[data-swipe-handle]`,
 * the panel's title, `touch-action: none`) is where a drag in any direction is always the swipe's, at any speed. While dragging sideways the panel follows the finger; released short of the threshold it
 * springs back. Never from an option, a button, a link or a text field, and never while text is
 * selected. With `prefers-reduced-motion` nothing slides: the swap is instant.
 *
 * Styles go through the CSSOM (the phone's CSP refuses style attributes from markup).
 */

export type SwipeDirection = 'left' | 'right' | 'up';

/** How far a finger moves before its intent is read. */
export const SWIPE_SLOP_PX = 10;
/** A sideways swipe past this many px, or this share of the panel's width (whichever is less), pages. */
export const SWIPE_MIN_PX = 60;
export const SWIPE_FRACTION = 0.25;
/** A quick flick pages at a shorter distance: px per ms. */
export const SWIPE_FLICK_VELOCITY = 0.5;
export const SWIPE_FLICK_MIN_PX = 30;
/** Upward: this far, and from the panel's body at least this fast (a slower drag up there is a scroll). */
export const SWIPE_UP_MIN_PX = 60;
export const SWIPE_UP_VELOCITY = 0.4;

export type SwipeAxis = 'pending' | 'x' | 'y';

/** Which way a drag is going, once it has moved past the slop: sideways must clearly dominate. */
export function swipeAxis(dx: number, dy: number): SwipeAxis {
  if (Math.hypot(dx, dy) < SWIPE_SLOP_PX) return 'pending';
  return Math.abs(dx) > Math.abs(dy) * 1.5 ? 'x' : 'y';
}

export interface SwipeRelease {
  dx: number;
  dy: number;
  /** Milliseconds from down to up. */
  ms: number;
  /** The panel's width. */
  width: number;
  /** The axis the drag was read as. */
  axis: SwipeAxis;
  /** It started on the panel's grip, where nothing scrolls: a drag up needs no speed to tell it from a scroll. */
  grip?: boolean;
}

/** What a released drag was, or null (it springs back / it was a scroll). */
export function classifySwipe(r: SwipeRelease): SwipeDirection | null {
  const ms = Math.max(1, r.ms);
  if (r.axis === 'x') {
    const dist = Math.abs(r.dx);
    const far = dist >= Math.min(SWIPE_MIN_PX, Math.max(1, r.width) * SWIPE_FRACTION);
    const flick = dist >= SWIPE_FLICK_MIN_PX && dist / ms >= SWIPE_FLICK_VELOCITY;
    if (!far && !flick) return null;
    return r.dx < 0 ? 'left' : 'right';
  }
  if (r.axis === 'y' && r.dy < 0) {
    const up = -r.dy;
    return up >= SWIPE_UP_MIN_PX && (r.grip || up / ms >= SWIPE_UP_VELOCITY) && Math.abs(r.dx) < up ? 'up' : null;
  }
  return null;
}

/** Where a swipe must never start: a control keeps its own tap, a text field its own drag, and what is open over the screen (a page being read) scrolls by itself. */
export const SWIPE_IGNORE = 'button, a, input, textarea, select, label, [role="radio"], [role="checkbox"], [contenteditable="true"], [popover]';

export interface SwipePanelOptions {
  enabled: boolean;
  onSwipe: (direction: SwipeDirection) => void;
}

const reducedMotion = (): boolean =>
  typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;

const selecting = (): boolean => {
  const sel = typeof getSelection === 'function' ? getSelection() : null;
  return !!sel && !sel.isCollapsed && sel.toString().length > 0;
};

/** A subtle tick where the device has one. */
export function hapticTick(): void {
  try {
    if (typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function') navigator.vibrate(8);
  } catch {
    // Not allowed here (no user activation): the tick is a nicety.
  }
}

/** Svelte action: swipe a panel left / right / up. */
export function swipePanel(node: HTMLElement, options: SwipePanelOptions) {
  let opts = options;
  let drag: { id: number; x: number; y: number; t: number; axis: SwipeAxis; handle: boolean } | null = null;
  const onHandle = (target: EventTarget | null): boolean => !!(target as Element | null)?.closest?.('[data-swipe-handle]');

  const settle = (animate: boolean) => {
    if (animate && !reducedMotion()) {
      node.style.transition = 'transform 180ms cubic-bezier(.2,.9,.3,1.2)';
      node.style.transform = '';
    } else {
      node.style.transition = '';
      node.style.transform = '';
    }
  };
  const blocked = (target: EventTarget | null): boolean =>
    !opts.enabled || !!(target as Element | null)?.closest?.(SWIPE_IGNORE) || selecting();

  const down = (e: PointerEvent) => {
    if (drag || e.pointerType === 'mouse' || blocked(e.target)) return;
    drag = { id: e.pointerId, x: e.clientX, y: e.clientY, t: e.timeStamp || performance.now(), axis: 'pending', handle: onHandle(e.target) };
  };
  const move = (e: PointerEvent) => {
    if (!drag || e.pointerId !== drag.id) return;
    const dx = e.clientX - drag.x;
    const dy = e.clientY - drag.y;
    if (drag.axis === 'pending') drag.axis = swipeAxis(dx, dy);
    if (drag.axis !== 'x' || reducedMotion()) return;
    node.style.transition = 'none';
    node.style.transform = `translateX(${dx}px)`;
  };
  const up = (e: PointerEvent) => {
    if (!drag || e.pointerId !== drag.id) return;
    const d = drag;
    drag = null;
    const dx = e.clientX - d.x;
    const axis = d.axis === 'pending' ? swipeAxis(dx, e.clientY - d.y) : d.axis;
    // Vertical is the touch handler's (below) — the pointer may or may not have been cancelled — except from
    // the grip, where nothing scrolls and the pointer sees the whole drag.
    const dir = axis === 'x' || (axis === 'y' && d.handle)
      ? classifySwipe({ dx, dy: e.clientY - d.y, ms: (e.timeStamp || performance.now()) - d.t, width: node.offsetWidth, axis, grip: d.handle })
      : null;
    if (!dir || selecting()) {
      settle(axis === 'x');
      return;
    }
    settle(false);
    finish(dir);
  };
  const cancel = (e: PointerEvent) => {
    if (!drag || e.pointerId !== drag.id) return;
    // The browser took the drag as a scroll: it was never a sideways swipe.
    drag = null;
    settle(true);
  };

  // The upward flick, from the touch itself.
  let touch: { id: number; x: number; y: number; t: number; scroll: number } | null = null;
  const scroller = (): Element | null => {
    let el: Element | null = node.parentElement;
    while (el && el !== document.documentElement) {
      const oy = getComputedStyle(el).overflowY;
      if ((oy === 'auto' || oy === 'scroll') && el.scrollHeight > el.clientHeight) return el;
      el = el.parentElement;
    }
    return document.scrollingElement;
  };
  const touchStart = (e: TouchEvent) => {
    // From the grip the pointer handler reads the whole drag.
    if (e.touches.length !== 1 || blocked(e.target) || onHandle(e.target)) {
      touch = null;
      return;
    }
    const t = e.touches[0];
    touch = { id: t.identifier, x: t.clientX, y: t.clientY, t: e.timeStamp || performance.now(), scroll: scroller()?.scrollTop ?? 0 };
  };
  const touchEnd = (e: TouchEvent) => {
    if (!touch) return;
    const start = touch;
    touch = null;
    const t = Array.from(e.changedTouches).find((c) => c.identifier === start.id);
    if (!t) return;
    const dx = t.clientX - start.x;
    const dy = t.clientY - start.y;
    if (swipeAxis(dx, dy) !== 'y') return;
    // It scrolled the list: a scroll, not a swipe.
    if (Math.abs((scroller()?.scrollTop ?? 0) - start.scroll) > 2) return;
    const dir = classifySwipe({ dx, dy, ms: (e.timeStamp || performance.now()) - start.t, width: node.offsetWidth, axis: 'y' });
    if (dir === 'up' && !selecting()) finish(dir);
  };

  const finish = (dir: SwipeDirection) => {
    hapticTick();
    opts.onSwipe(dir);
  };

  node.addEventListener('pointerdown', down);
  node.addEventListener('pointermove', move);
  node.addEventListener('pointerup', up);
  node.addEventListener('pointercancel', cancel);
  node.addEventListener('touchstart', touchStart, { passive: true });
  node.addEventListener('touchend', touchEnd, { passive: true });
  return {
    update(next: SwipePanelOptions) {
      opts = next;
    },
    destroy() {
      node.removeEventListener('pointerdown', down);
      node.removeEventListener('pointermove', move);
      node.removeEventListener('pointerup', up);
      node.removeEventListener('pointercancel', cancel);
      node.removeEventListener('touchstart', touchStart);
      node.removeEventListener('touchend', touchEnd);
    }
  };
}
