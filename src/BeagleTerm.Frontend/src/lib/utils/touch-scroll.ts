/**
 * One-finger vertical drag → wheel notches, for a terminal whose program draws its own scrolling (a full-screen
 * TUI on the alternate screen: Claude Code's fullscreen mode, less, htop). The browser's own touch scrolling has
 * nothing to scroll there — the alternate screen has no scrollback — so a drag did nothing, on the phone and on a
 * touchscreen alike. Shared by both: the phone turns each notch into the bytes the program asked for
 * (`mobile/drag-scroll.ts`), the desktop hands xterm a wheel event so xterm does exactly what a mouse wheel does
 * (`pty-setup.ts`).
 *
 * The tracker decides only WHEN a notch happens; what a notch sends is the caller's. It leaves alone:
 *  - a tap and a press-and-hold (no movement past {@link SLOP_PX}): focus, links, long-press selection;
 *  - a sideways drag (the first {@link SLOP_PX} of movement decides the axis for the whole gesture);
 *  - two fingers (a pinch);
 *  - a drag the caller does not `claim` — the normal buffer, whose scrollback the browser/xterm already scrolls,
 *    or a zoomed-in view that can still pan in that direction (it pans first, then notches at the edge).
 *
 * Direction is the touch convention: a finger moving DOWN pulls earlier content into view, i.e. wheel UP.
 */

export type WheelDirection = 'up' | 'down';

export interface Point {
  x: number;
  y: number;
}

/** Movement under this many px is a tap or a hold, not a drag. */
export const SLOP_PX = 10;
/** Finger travel per notch: about a text line on a phone, so a short flick moves a few. */
export const NOTCH_PX = 24;
/** A release faster than this (px/ms) keeps scrolling for a moment, as a native fling does. */
export const FLING_MIN_VELOCITY = 0.4;
/** The most notches a fling adds. */
export const FLING_MAX_NOTCHES = 12;
/** Deceleration of a fling, px/ms². */
const FLING_DECEL = 0.003;

/**
 * The notches a release at `velocity` px/ms (signed: positive = finger moving down) still produces, as a list of
 * delays in ms from the release: a fling decelerates, so the gaps widen. Empty below {@link FLING_MIN_VELOCITY}.
 */
export function flingSchedule(velocity: number, notchPx = NOTCH_PX): { direction: WheelDirection; delays: number[] } {
  const direction: WheelDirection = velocity > 0 ? 'up' : 'down';
  const v = Math.abs(velocity);
  if (!(v >= FLING_MIN_VELOCITY)) return { direction, delays: [] };
  // Distance travelled while decelerating to rest: v²/2a. Time to reach distance d: (v - sqrt(v² - 2ad)) / a.
  const distance = (v * v) / (2 * FLING_DECEL);
  const count = Math.min(FLING_MAX_NOTCHES, Math.floor(distance / notchPx));
  const delays: number[] = [];
  for (let i = 1; i <= count; i++) {
    const d = i * notchPx;
    delays.push(Math.round((v - Math.sqrt(Math.max(0, v * v - 2 * FLING_DECEL * d))) / FLING_DECEL));
  }
  return { direction, delays };
}

export interface TouchScrollOptions {
  /**
   * Whether this drag is ours: called once the gesture is known to be vertical, and again on each move (so a view
   * that pans first and reaches its edge starts notching there). False leaves the touch to the browser.
   */
  claim: (direction: WheelDirection, at: Point) => boolean;
  /** One notch, at the finger's position (client coordinates). */
  notch: (direction: WheelDirection, at: Point) => void;
  notchPx?: number;
  /** Timers, for the fling (tests pass fakes). */
  setTimer?: (fn: () => void, ms: number) => unknown;
  clearTimer?: (handle: unknown) => void;
  now?: () => number;
}

export interface TouchScrollTracker {
  start(touches: ArrayLike<{ clientX: number; clientY: number }>): void;
  /** Returns true when the move was taken (the caller should `preventDefault` it if it can). */
  move(touches: ArrayLike<{ clientX: number; clientY: number }>): boolean;
  end(touches: ArrayLike<{ clientX: number; clientY: number }>): void;
  /** Stops a fling in progress. */
  cancel(): void;
}

/** The tracker, DOM-free: feed it the touch lists of touchstart / touchmove / touchend. */
export function createTouchScroll(options: TouchScrollOptions): TouchScrollTracker {
  const notchPx = options.notchPx ?? NOTCH_PX;
  const setTimer = options.setTimer ?? ((fn: () => void, ms: number) => setTimeout(fn, ms));
  const clearTimer = options.clearTimer ?? ((h: unknown) => clearTimeout(h as ReturnType<typeof setTimeout>));
  const now = options.now ?? (() => performance.now());

  let origin: Point | null = null;
  let last: Point | null = null;
  let axis: 'none' | 'vertical' | 'horizontal' = 'none';
  /** Travel not yet turned into a notch (signed, px; positive = finger down). */
  let pending = 0;
  let taking = false;
  /** Recent samples for the release velocity. */
  let samples: Array<{ t: number; y: number }> = [];
  let timers: unknown[] = [];

  function cancel(): void {
    for (const t of timers) clearTimer(t);
    timers = [];
  }

  function reset(): void {
    origin = last = null;
    axis = 'none';
    pending = 0;
    taking = false;
    samples = [];
  }

  return {
    start(touches) {
      cancel();
      reset();
      if (touches.length !== 1) return;
      origin = last = { x: touches[0].clientX, y: touches[0].clientY };
      samples = [{ t: now(), y: origin.y }];
    },

    move(touches) {
      if (touches.length !== 1 || !origin || !last) {
        // A second finger: a pinch, never a scroll.
        reset();
        return false;
      }
      const at = { x: touches[0].clientX, y: touches[0].clientY };
      if (axis === 'none') {
        const dx = at.x - origin.x;
        const dy = at.y - origin.y;
        if (Math.max(Math.abs(dx), Math.abs(dy)) < SLOP_PX) return false;
        axis = Math.abs(dy) > Math.abs(dx) ? 'vertical' : 'horizontal';
        // The slop counts: the first notch comes after notchPx of travel, not notchPx past the slop.
        last = { x: at.x, y: origin.y };
      }
      if (axis !== 'vertical') return false;

      const dy = at.y - last.y;
      last = at;
      const t = now();
      samples.push({ t, y: at.y });
      while (samples.length > 2 && t - samples[0].t > 100) samples.shift();
      if (dy === 0) return taking;

      const direction: WheelDirection = dy > 0 ? 'up' : 'down';
      if (!options.claim(direction, at)) {
        // The browser scrolls it (or pans a zoomed view); begin counting afresh if it later reaches an edge.
        taking = false;
        pending = 0;
        return false;
      }
      taking = true;
      // A change of direction drops the travel the other way.
      if (pending !== 0 && Math.sign(pending) !== Math.sign(dy)) pending = 0;
      pending += dy;
      while (Math.abs(pending) >= notchPx) {
        options.notch(pending > 0 ? 'up' : 'down', at);
        pending -= Math.sign(pending) * notchPx;
      }
      return true;
    },

    end(touches) {
      if (touches.length > 0) {
        // A finger lifted from a pinch; whatever remains is not a fresh drag.
        reset();
        return;
      }
      const wasTaking = taking && axis === 'vertical';
      const at = last;
      const first = samples[0];
      const tail = samples[samples.length - 1];
      reset();
      if (!wasTaking || !at || !first || !tail || tail.t <= first.t) return;
      const velocity = (tail.y - first.y) / (tail.t - first.t);
      const { direction, delays } = flingSchedule(velocity, notchPx);
      for (const ms of delays) {
        timers.push(
          setTimer(() => {
            if (options.claim(direction, at)) options.notch(direction, at);
          }, ms)
        );
      }
    },

    cancel
  };
}

/**
 * Whether a wheel over an xterm goes to its PROGRAM rather than its scrollback: the alternate screen (xterm turns
 * the wheel into arrows there), or mouse reporting that includes the wheel (?1000/1002/1003 — xterm's `vt200`,
 * `drag`, `any`; X10 reports presses only). Structural, so it can be tested without loading the emulator.
 */
export function terminalDrawsItsOwnScroll(terminal: {
  buffer: { active: { type: string } };
  modes: { mouseTrackingMode: string };
}): boolean {
  const mouse = terminal.modes.mouseTrackingMode;
  return terminal.buffer.active.type === 'alternate' || mouse === 'vt200' || mouse === 'drag' || mouse === 'any';
}

/**
 * Whether a drag in `direction` over an xterm is the terminal's to take: always when the wheel goes to its program
 * ({@link terminalDrawsItsOwnScroll}); in the normal buffer while its scrollback can still move that way, so the
 * drag scrolls the scrollback exactly as a wheel does. At either end of the scrollback the drag is left to the page.
 * xterm's own touch handling is not relied on: under a touchscreen it moved nothing (touch-scroll-desktop.spec.ts).
 */
export function terminalTakesDrag(
  terminal: {
    buffer: { active: { type: string; viewportY: number; baseY: number } };
    modes: { mouseTrackingMode: string };
  },
  direction: WheelDirection
): boolean {
  if (terminalDrawsItsOwnScroll(terminal)) return true;
  const b = terminal.buffer.active;
  return direction === 'up' ? b.viewportY > 0 : b.viewportY < b.baseY;
}

/**
 * Wires a tracker to `node`'s touch events. `touchmove` is non-passive so a taken move can be cancelled (no
 * overscroll bounce, no pull-to-refresh); everything else stays passive. Capture phase, so it sees the touch before
 * whatever is inside (xterm's own gesture handling) decides anything — it never stops propagation.
 */
export function attachTouchScroll(node: HTMLElement, options: TouchScrollOptions): () => void {
  const tracker = createTouchScroll(options);
  const start = (e: TouchEvent) => tracker.start(e.touches);
  const move = (e: TouchEvent) => {
    if (tracker.move(e.touches) && e.cancelable) e.preventDefault();
  };
  const end = (e: TouchEvent) => tracker.end(e.touches);
  node.addEventListener('touchstart', start, { passive: true, capture: true });
  node.addEventListener('touchmove', move, { passive: false, capture: true });
  node.addEventListener('touchend', end, { passive: true, capture: true });
  node.addEventListener('touchcancel', end, { passive: true, capture: true });
  return () => {
    tracker.cancel();
    node.removeEventListener('touchstart', start, { capture: true });
    node.removeEventListener('touchmove', move, { capture: true });
    node.removeEventListener('touchend', end, { capture: true });
    node.removeEventListener('touchcancel', end, { capture: true });
  };
}
