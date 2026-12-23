/**
 * How far up the notifications in the window's corner sit, so that they never lie over a place the user types and
 * presses buttons: a command bar (its Start / Cancel, Run, the machine) or a chat's entry.
 *
 * One that waits for the user ("Connection failed") does not fade. It lay over the right end of the command bar for
 * as long as it was open, and a press on the bar's Cancel hit the notification instead.
 *
 * The rule: the lowest place that holds the whole stack without touching a bar in its column. Where no place holds
 * all of it, the tallest free one, and the stack scrolls inside it (`maxHeight`).
 */
export interface Box {
  left: number;
  right: number;
  top: number;
  bottom: number;
}

export interface ToastPlacementInput {
  viewportHeight: number;
  /** The stack's own column and the height it wants. */
  left: number;
  right: number;
  height: number;
  /** The entry bars on screen. */
  bars: readonly Box[];
}

export interface ToastPlacement {
  /** Distance from the window's lower edge. */
  bottom: number;
  maxHeight: number;
}

/** Above the status bar. */
export const TOAST_BOTTOM = 36;
/** Below the desktop tabs. */
export const TOAST_TOP = 48;
/** Kept free between the stack and a bar. */
export const TOAST_GAP = 8;

export function placeToasts({ viewportHeight, left, right, height, bars }: ToastPlacementInput): ToastPlacement {
  const inColumn = bars
    .filter((b) => b.bottom > b.top && b.right > left && b.left < right)
    .sort((a, b) => b.bottom - a.bottom);

  let best: ToastPlacement | null = null;
  let floor = viewportHeight - TOAST_BOTTOM;
  // The free stretch below each bar, from the window's lower edge up; the last one reaches the top.
  for (const ceiling of [...inColumn, null]) {
    const top = ceiling ? ceiling.bottom + TOAST_GAP : TOAST_TOP;
    const room = Math.max(0, floor - top);
    const here = { bottom: viewportHeight - floor, maxHeight: room };
    if (room >= height) return here;
    if (!best || room > best.maxHeight) best = here;
    if (ceiling) floor = Math.min(floor, ceiling.top - TOAST_GAP);
  }
  return best!;
}
