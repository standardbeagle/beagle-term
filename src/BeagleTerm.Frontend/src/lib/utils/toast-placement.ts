/**
 * How far up the notifications in the window's corner sit, so that they never lie over a place the user types and
 * presses buttons: a command bar (its Start / Cancel, Run, the machine) or a chat's entry.
 *
 * One that waits for the user ("Connection failed") does not fade. It lay over the right end of the command bar for
 * as long as it was open, and a press on the bar's Cancel hit the notification instead.
 *
 * The rule: the lowest place that holds the whole stack without touching a bar in its column. Where no place holds
 * all of it, the tallest free one, and the stack scrolls inside it (`maxHeight`). The leader's menu counts as a bar
 * while that leaves room to read a notification; in a window too short for both, the menu lies over the stack.
 * Where no place has room to read one at all (a window under 400px high with a tall bar; one 720px high with a long
 * question in one pane and a command of many lines in another), the stack keeps its least
 * height and reaches over the bar: a notification that nobody can read or close helps less.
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
  /** The leader's menu, while it is open. */
  menu?: Box;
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
/** The least that shows a notification's first line and its ×. The stack is never made shorter. */
export const TOAST_ROOM = 72;

export function placeToasts(input: ToastPlacementInput): ToastPlacement {
  const { bars, menu, height } = input;
  const enough = Math.min(height, TOAST_ROOM);
  if (menu) {
    const besideMenu = lowestFree(input, [...bars, menu]);
    if (besideMenu.maxHeight >= enough) return besideMenu;
  }
  const free = lowestFree(input, bars);
  if (free.maxHeight >= enough) return free;
  // Over the bar, but its × still inside the window and below the tabs.
  const highest = Math.max(0, input.viewportHeight - TOAST_TOP - enough);
  return { bottom: Math.min(free.bottom, highest), maxHeight: enough };
}

function lowestFree({ viewportHeight, left, right, height }: ToastPlacementInput, bars: readonly Box[]): ToastPlacement {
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
