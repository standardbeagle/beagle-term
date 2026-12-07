/**
 * The settings drawer opens from the left: the ☰ button, or a swipe that starts just INSIDE Android's back-gesture
 * band — the outer `EDGE_PX` belong to the system (swipe-dismiss.ts), so a drag that begins there is the system's,
 * never ours. Closing is a swipe left on the drawer, a tap on the scrim, Esc, or the ✕.
 */
import { EDGE_PX, SLOP_PX } from './swipe-dismiss';

/** How far inside the system band a drawer swipe may begin. */
export const DRAWER_ZONE_PX = 28;
/** How far a drag must travel to open (or close) the drawer. */
export const DRAWER_TRIGGER_PX = 64;

/** Whether a touch at `x` (CSS px from the left edge) may start opening the drawer. */
export const drawerSwipeMayStart = (x: number): boolean => x >= EDGE_PX && x <= EDGE_PX + DRAWER_ZONE_PX;

/** A finished drag's verdict: open on a mostly-horizontal rightward drag past the trigger. */
export function drawerDragOpens(dx: number, dy: number): boolean {
  return dx >= DRAWER_TRIGGER_PX && Math.abs(dx) > Math.abs(dy) * 1.5;
}

export function drawerDragCloses(dx: number, dy: number): boolean {
  return dx <= -DRAWER_TRIGGER_PX && Math.abs(dx) > Math.abs(dy) * 1.5;
}

/** Svelte action on the page: a swipe from the drawer zone calls `onOpen`. */
export function edgeSwipeOpen(node: HTMLElement, options: { enabled: boolean; onOpen: () => void }) {
  let opts = options;
  let start: { x: number; y: number } | null = null;
  const down = (e: TouchEvent) => {
    if (!opts.enabled || e.touches.length !== 1) return;
    const t = e.touches[0];
    start = drawerSwipeMayStart(t.clientX) ? { x: t.clientX, y: t.clientY } : null;
  };
  const up = (e: TouchEvent) => {
    if (!start) return;
    const t = e.changedTouches[0];
    const dx = t ? t.clientX - start.x : 0;
    const dy = t ? t.clientY - start.y : 0;
    start = null;
    if (Math.abs(dx) > SLOP_PX && drawerDragOpens(dx, dy)) opts.onOpen();
  };
  const cancel = () => (start = null);
  node.addEventListener('touchstart', down, { passive: true });
  node.addEventListener('touchend', up, { passive: true });
  node.addEventListener('touchcancel', cancel, { passive: true });
  return {
    update(next: { enabled: boolean; onOpen: () => void }) {
      opts = next;
    },
    destroy() {
      node.removeEventListener('touchstart', down);
      node.removeEventListener('touchend', up);
      node.removeEventListener('touchcancel', cancel);
    }
  };
}

/** Svelte action on the drawer panel: a swipe left calls `onClose`. */
export function swipeClose(node: HTMLElement, onClose: () => void) {
  let cb = onClose;
  let start: { x: number; y: number } | null = null;
  const down = (e: TouchEvent) => {
    if (e.touches.length !== 1) return;
    start = { x: e.touches[0].clientX, y: e.touches[0].clientY };
  };
  const up = (e: TouchEvent) => {
    if (!start) return;
    const t = e.changedTouches[0];
    const dx = t ? t.clientX - start.x : 0;
    const dy = t ? t.clientY - start.y : 0;
    start = null;
    if (drawerDragCloses(dx, dy)) cb();
  };
  node.addEventListener('touchstart', down, { passive: true });
  node.addEventListener('touchend', up, { passive: true });
  return {
    update(next: () => void) {
      cb = next;
    },
    destroy() {
      node.removeEventListener('touchstart', down);
      node.removeEventListener('touchend', up);
    }
  };
}
