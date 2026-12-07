/**
 * The terminal view's text size on a phone (`WatchScreen.svelte`), as pure rules.
 *
 * The phone draws the desktop's own cols×rows as DOM rows and never resizes the terminal (DESIGN.md "Mobile UI ›
 * Terminal view": a phone NEVER changes a desktop terminal's geometry). So zooming is the phone's font size and
 * nothing else: no request leaves the page, the desktop keeps its size, and the rows stay the desktop's rows.
 *
 * A size is either `null` — fit the terminal's width to the screen, which is what a new device starts with — or a
 * font size in CSS px the user chose (A−/A+ or a pinch), clamped to [MIN_FONT_PX, MAX_FONT_PX]. Going smaller than
 * the fit, by either means, lands on fit: there is nothing to read in a screen narrower than the phone. The chosen
 * size is remembered on this device (localStorage), not on the host: another phone has another screen.
 */

/** The smallest size a user can choose; fit may be smaller still for a wide terminal. */
export const MIN_FONT_PX = 8;
export const MAX_FONT_PX = 28;
/** One A−/A+ press. */
export const FONT_STEP_PX = 1;
/** A monospace cell is about this wide for its font size. */
export const CELL_EM = 0.6;
/** The smallest fit (a very wide terminal on a narrow phone is then panned sideways). */
export const MIN_FIT_PX = 4;
/** Where the size is kept on this device. */
export const ZOOM_STORAGE_KEY = 'beagle.mobile.terminalFontPx';

export type TermFontSize = number | null;

export const clampFont = (px: number): number => Math.max(MIN_FONT_PX, Math.min(MAX_FONT_PX, px));

/** The font size at which `cols` columns fill `width` CSS px (less the grid's padding). */
export function fitFontPx(width: number, cols: number): number {
  const fit = (Math.max(0, width - 12)) / (Math.max(1, cols) * CELL_EM);
  return Math.max(MIN_FIT_PX, Math.min(MAX_FONT_PX, fit));
}

/** The size drawn: the chosen one, else the fit. */
export const effectiveFontPx = (chosen: TermFontSize, fitPx: number): number => chosen ?? fitPx;

/**
 * A chosen size, normalised: clamped, and back to fit (null) when it would not be larger than the fit — or, for A−,
 * when it goes below the smallest size (the next step down from the smallest size is the whole width).
 */
export function settle(px: number, fitPx: number, belowMinIsFit = false): TermFontSize {
  if (!Number.isFinite(px)) return null;
  if (belowMinIsFit && px < MIN_FONT_PX - 0.01) return null;
  const c = clampFont(px);
  return c <= fitPx + 0.01 ? null : Math.round(c * 10) / 10;
}

/** A+ (`+1`) or A− (`-1`) from what is drawn now. */
export function stepFont(chosen: TermFontSize, fitPx: number, direction: 1 | -1): TermFontSize {
  if (direction < 0 && chosen === null) return null;
  const from = effectiveFontPx(chosen, fitPx);
  // Whole pixels: from a fractional fit, A+ goes to the next whole size up, A− to the next one down. From a fit
  // below the minimum, the first A+ goes to the smallest size a user can choose.
  const next = direction > 0 ? Math.max(MIN_FONT_PX, Math.floor(from + 0.01) + FONT_STEP_PX) : Math.ceil(from - 0.01) - FONT_STEP_PX;
  return settle(next, fitPx, direction < 0);
}

export const canGrow = (chosen: TermFontSize, fitPx: number): boolean => effectiveFontPx(chosen, fitPx) < MAX_FONT_PX - 0.01;
export const canShrink = (chosen: TermFontSize): boolean => chosen !== null;

/** A pinch: the size it started at, scaled by how far the fingers moved apart. */
export function pinchFont(startPx: number, startDistance: number, distance: number, fitPx: number): TermFontSize {
  if (!(startDistance > 0) || !(distance > 0)) return null;
  const px = startPx * (distance / startDistance);
  // Pinched in past the whole width: fit. Between the fit and the smallest size: the smallest size.
  return px <= fitPx ? null : settle(px, fitPx);
}

type KV = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

function storage(): KV | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    // A private window, or storage switched off: the size simply is not remembered.
    return null;
  }
}

/** The size this device last chose, or null (fit). Anything unreadable is fit. */
export function loadFont(store: KV | null = storage()): TermFontSize {
  try {
    const raw = store?.getItem(ZOOM_STORAGE_KEY);
    if (!raw) return null;
    const n = Number(raw);
    return Number.isFinite(n) ? clampFont(n) : null;
  } catch {
    return null;
  }
}

export function saveFont(px: TermFontSize, store: KV | null = storage()): void {
  try {
    if (px === null) store?.removeItem(ZOOM_STORAGE_KEY);
    else store?.setItem(ZOOM_STORAGE_KEY, String(clampFont(px)));
  } catch {
    // Quota or a locked store: the size applies now and is not remembered.
  }
}

export interface TouchPoint {
  clientX: number;
  clientY: number;
}

export interface PinchHooks {
  /** The size drawn now (chosen or fit), in px. */
  current(): number;
  fit(): number;
  /** While the fingers move: the size to draw. */
  apply(size: TermFontSize): void;
  /** When the pinch ends: the size to keep (remembered). */
  commit(size: TermFontSize): void;
}

/**
 * Two fingers on the screen change its font size. Fed touch lists (Touch Events, which Android Chrome keeps
 * delivering through a native pan — pointer events would be cancelled the moment the browser takes the pan). One
 * finger is left alone: it scrolls natively. The element carries `touch-action: pan-x pan-y`, so the browser never
 * zooms the page itself, and nothing here has to cancel an event.
 */
export function createPinch(hooks: PinchHooks) {
  let from: { distance: number; px: number } | null = null;
  let last: TermFontSize | undefined;
  const distance = (t: ArrayLike<TouchPoint>) => Math.hypot(t[0].clientX - t[1].clientX, t[0].clientY - t[1].clientY);
  return {
    get active(): boolean {
      return from !== null;
    },
    start(touches: ArrayLike<TouchPoint>): void {
      if (touches.length !== 2) return;
      const d = distance(touches);
      if (d > 0) from = { distance: d, px: hooks.current() };
      last = undefined;
    },
    /** True when the move was a pinch (it changed, or held, the size). */
    move(touches: ArrayLike<TouchPoint>): boolean {
      if (!from || touches.length !== 2) return false;
      const next = pinchFont(from.px, from.distance, distance(touches), hooks.fit());
      if (next !== last) {
        last = next;
        hooks.apply(next);
      }
      return true;
    },
    end(touches: ArrayLike<TouchPoint>): void {
      if (!from || touches.length >= 2) return;
      from = null;
      if (last !== undefined) hooks.commit(last);
      last = undefined;
    }
  };
}
