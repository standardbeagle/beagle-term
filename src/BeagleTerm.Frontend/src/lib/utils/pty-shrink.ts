/**
 * Shrink-to-content geometry for an exited inline PTY.
 *
 * Deliberately a module of its own rather than part of `pty-setup.ts`: the math here is pure and
 * structural — it never touches a real terminal — while `pty-setup.ts` imports `@xterm/xterm` plus
 * four addons. Keeping them together meant the unit test for a pure function pulled the whole
 * emulator into the test run, and it was the ONLY test that did. Vitest then had to optimize that
 * dependency set for a single late-running file, which deadlocked the run (two idle workers, no
 * CPU, no output) while the same file passed in isolation.
 *
 * `pty-setup.ts` re-exports both symbols, so callers are unaffected.
 */

/** Minimal buffer interface for shrink calculation (matches xterm IBuffer). */
export interface ShrinkBuffer {
  readonly length: number;
  getLine(y: number): { translateToString(trimRight?: boolean): string } | undefined;
}

/**
 * Wrapper height for a terminal that is still RUNNING and has drawn `usedLines` rows: the content,
 * never less than `minLines`, never more than the full inline height. A command whose output is a
 * few lines (`git pull`) used to occupy the full height until it exited and then snap to its
 * content; fitting as it goes removes the jump. Only the visible wrapper follows this — the PTY's
 * row count stays at the full geometry, so the program is never sent a resize for it.
 *
 * @param alternateScreen  a full-screen program (htop, vim) owns the whole area: full height.
 */
export function computeLiveFitHeight(
  usedLines: number,
  cellHeight: number,
  borderH: number,
  maxHeight: number,
  alternateScreen = false,
  minLines = 1,
): number {
  if (alternateScreen || !(cellHeight > 0)) return maxHeight;
  const lines = Math.max(minLines, usedLines);
  return Math.min(maxHeight, Math.ceil(lines * cellHeight + borderH));
}

/** The cursor half of xterm's IBuffer. */
export interface CursorBuffer {
  readonly type?: 'normal' | 'alternate';
  readonly baseY: number;
  readonly cursorY: number;
}

/**
 * The highest row the cursor has reached on the NORMAL screen — the fallback height
 * `computeShrinkHeight` uses when the buffer reads empty. A full-screen program's cursor does not
 * count: htop parks it on its function-key bar, the last row, and the alternate screen it drew
 * there is gone once it exits. Counting it made an exited htop keep its full height over an
 * empty normal buffer.
 */
export function nextMaxCursorY(prev: number, buf: CursorBuffer): number {
  if (buf.type === 'alternate') return prev;
  return Math.max(prev, buf.baseY + buf.cursorY);
}

/**
 * Compute how many rows an exited terminal should display and the wrapper height.
 * @param buf          xterm active buffer
 * @param cellHeight   CSS-pixel height of one cell row
 * @param borderH      total vertical border (top + bottom) in CSS pixels
 * @param maxCursorY   highest cursor Y seen during the session (fallback when buffer is cleared)
 * @returns            { usedLines, height } — usedLines is the row count, height includes borders
 */
export function computeShrinkHeight(
  buf: ShrinkBuffer,
  cellHeight: number,
  borderH: number,
  maxCursorY = 0,
): { usedLines: number; height: number } {
  // Scan backwards for last non-empty line
  let usedLines = 0;
  for (let i = buf.length - 1; i >= 0; i--) {
    const line = buf.getLine(i);
    if (line && line.translateToString(true).trim() !== '') {
      usedLines = i + 1;
      break;
    }
  }
  // Fallback: use tracked max cursor position if buffer was cleared by resize
  if (usedLines === 0 && maxCursorY > 0) {
    usedLines = maxCursorY + 1;
  }
  if (usedLines === 0) usedLines = 1;
  const height = Math.ceil(usedLines * cellHeight + borderH);
  return { usedLines, height };
}

/**
 * Whether a program has put anything on screen yet: text on some line, or the alternate screen
 * (a full-screen program such as opencode paints with coloured blanks, which read as empty text).
 * Until it has, the block shows what it is waiting for (InlinePtyTerminal's waiting strip).
 */
export function hasDrawn(buf: ShrinkBuffer & { readonly type?: 'normal' | 'alternate' }): boolean {
  if (buf.type === 'alternate') return true;
  for (let i = 0; i < buf.length; i++) {
    if (buf.getLine(i)?.translateToString(true).trim()) return true;
  }
  return false;
}

/**
 * A card-sized window onto a running terminal (docs/features/cli.md, Decision 2: the focused card's 60 % and the
 * others' 3-line glance). The terminal keeps its full size — its rows, and so the PTY's, never change for a card
 * size — and this says how tall the visible window is and how far the terminal is slid up inside it, so the rows
 * that matter (the last drawn row and the cursor, whichever is lower) sit at the window's bottom.
 *
 * @param rows        the terminal's row count (the PTY's)
 * @param usedLines   rows drawn, counted over the whole buffer (computeShrinkHeight)
 * @param baseY       the first row of the live screen within the buffer (scrollback above it)
 * @param cursorY     the cursor's row within the live screen
 * @param maxPx       the window's ceiling (the card's size), terminal area only
 */
export function cardWindow(
  view: { rows: number; usedLines: number; baseY: number; cursorY: number },
  cellHeight: number,
  maxPx: number
): { heightPx: number; offsetPx: number } {
  if (!(cellHeight > 0) || !(view.rows > 0)) return { heightPx: Math.max(0, maxPx), offsetPx: 0 };
  const lastDrawn = view.usedLines - 1 - view.baseY;
  const bottom = Math.min(view.rows - 1, Math.max(0, view.cursorY, lastDrawn));
  const contentPx = (bottom + 1) * cellHeight;
  const ceiling = Math.max(cellHeight, Math.floor(maxPx / cellHeight) * cellHeight);
  const heightPx = Math.min(contentPx, ceiling);
  return { heightPx, offsetPx: contentPx - heightPx };
}
