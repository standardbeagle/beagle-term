/**
 * What a drag's notch (`lib/utils/touch-scroll.ts`) sends to the terminal on the phone, read from the modes the
 * program set (the watch stream's `input`, docs/features/term-watch.md). The rule is the desktop's: a notch is what
 * one turn of a mouse wheel over xterm sends in the same program, so phone and desktop scroll it alike.
 *
 *  - Mouse reporting on (?1000/1002/1003): a wheel report at the finger's cell — button 64 up, 65 down — in the
 *    encoding the program asked for. Claude Code's fullscreen mode (alt screen, ?1003 + SGR ?1006) scrolls its
 *    transcript on these.
 *  - Alternate screen, no mouse: an Up or Down arrow, in the DECCKM spelling (xterm's alternate-scroll: one arrow
 *    per wheel event). A pager, or a TUI that reads arrows.
 *  - Normal buffer, no mouse: nothing is sent. Its history is ordinary scrollback, which is the shell's text — a
 *    drag there pans the view, and never types into a prompt.
 *
 * `sgr-pixels` (?1016) is left alone: it wants pixel coordinates in the desktop's cell size, which the phone does
 * not know, and a wrong guess would land the report somewhere else on the screen.
 */
import type { WheelDirection } from '$lib/utils/touch-scroll';

export interface InputModes {
  /** Mouse tracking the program enabled: none, x10 (?9), vt200 (?1000), button (?1002), any (?1003). */
  mouse: 'none' | 'x10' | 'vt200' | 'button' | 'any';
  /** How mouse reports are spelt: default (X10 bytes), utf8 (?1005), sgr (?1006), urxvt (?1015), sgr-pixels (?1016). */
  encoding: 'default' | 'utf8' | 'sgr' | 'urxvt' | 'sgr-pixels';
  /** DECCKM (?1): arrows as `ESC O A` rather than `ESC [ A`. */
  appCursor: boolean;
}

export const PLAIN_INPUT: InputModes = { mouse: 'none', encoding: 'default', appCursor: false };

const MOUSE = new Set(['none', 'x10', 'vt200', 'button', 'any']);
const ENCODING = new Set(['default', 'utf8', 'sgr', 'urxvt', 'sgr-pixels']);

/** The watch line's `input`, or null when it is absent or malformed (a daemon too old to send it). */
export function parseInputModes(raw: unknown): InputModes | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.mouse !== 'string' || !MOUSE.has(r.mouse)) return null;
  return {
    mouse: r.mouse as InputModes['mouse'],
    encoding: typeof r.encoding === 'string' && ENCODING.has(r.encoding) ? (r.encoding as InputModes['encoding']) : 'default',
    appCursor: r.appCursor === true
  };
}

export type DragAction = 'wheel' | 'arrows' | 'none';

/**
 * What a vertical drag does, given the program's modes and which buffer is up. Unknown modes (a daemon too old to
 * send them) send nothing: an arrow guessed at a program that wanted wheel reports is not harmless — Claude Code
 * reads Up at its prompt as "recall the last prompt".
 */
export function dragAction(input: InputModes | null | undefined, alt: boolean): DragAction {
  if (!input) return 'none';
  const m = input;
  // X10 (?9) reports presses only — xterm sends it no wheel either.
  const reports = m.mouse === 'vt200' || m.mouse === 'button' || m.mouse === 'any';
  if (reports) return m.encoding === 'sgr-pixels' ? 'none' : 'wheel';
  return alt ? 'arrows' : 'none';
}

/** The largest coordinate the X10 byte encoding can carry (32 + 223 = 255). */
const X10_MAX = 223;

/**
 * One wheel report at 1-based `col`/`row`, in `encoding`. Null when it cannot be spelt (X10 bytes past column 223).
 */
export function wheelReport(direction: WheelDirection, col: number, row: number, encoding: InputModes['encoding']): string | null {
  const button = direction === 'up' ? 64 : 65;
  const x = Math.max(1, Math.floor(col));
  const y = Math.max(1, Math.floor(row));
  switch (encoding) {
    case 'sgr':
      return `\x1b[<${button};${x};${y}M`;
    case 'urxvt':
      return `\x1b[${button + 32};${x};${y}M`;
    case 'utf8':
      // ?1005: each value is 32+n as a character (UTF-8 encoded on the wire), up to 2015.
      if (x > 2015 || y > 2015) return null;
      return `\x1b[M${String.fromCharCode(button + 32)}${String.fromCharCode(x + 32)}${String.fromCharCode(y + 32)}`;
    case 'default':
      if (x > X10_MAX || y > X10_MAX) return null;
      return `\x1b[M${String.fromCharCode(button + 32)}${String.fromCharCode(x + 32)}${String.fromCharCode(y + 32)}`;
    default:
      return null;
  }
}

/** One arrow in the DECCKM spelling. */
export function arrowKey(direction: WheelDirection, appCursor: boolean): string {
  return `\x1b${appCursor ? 'O' : '['}${direction === 'up' ? 'A' : 'B'}`;
}

/** The bytes one notch sends at 1-based cell `col`/`row`, or null when a drag sends nothing here. */
export function notchBytes(
  direction: WheelDirection,
  cell: { col: number; row: number },
  input: InputModes | null | undefined,
  alt: boolean
): string | null {
  if (!input) return null;
  const m = input;
  switch (dragAction(m, alt)) {
    case 'wheel':
      return wheelReport(direction, cell.col, cell.row, m.encoding);
    case 'arrows':
      return arrowKey(direction, m.appCursor);
    default:
      return null;
  }
}

/**
 * The 1-based cell under client point `at` on a grid `rect` drawn at `cols`×`rows`, clamped to the screen (a finger
 * that strays off the grid still scrolls the program, at the nearest cell).
 */
export function cellAt(at: { x: number; y: number }, rect: { left: number; top: number; width: number; height: number },
  cols: number, rows: number): { col: number; row: number } {
  const cw = rect.width / Math.max(1, cols);
  const ch = rect.height / Math.max(1, rows);
  const col = cw > 0 ? Math.floor((at.x - rect.left) / cw) + 1 : 1;
  const row = ch > 0 ? Math.floor((at.y - rect.top) / ch) + 1 : 1;
  return { col: Math.min(Math.max(1, col), Math.max(1, cols)), row: Math.min(Math.max(1, row), Math.max(1, rows)) };
}
