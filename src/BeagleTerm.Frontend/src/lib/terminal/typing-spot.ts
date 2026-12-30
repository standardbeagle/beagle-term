/**
 * Where typed letters that their program has not shown yet are drawn over its screen, or nowhere when that is not certain
 * (TypingAtCursor.svelte). Pure.
 */
import { lettersOf, type TypingAhead, type TypingPoint, type TypingQueueView } from './typing-queue';

export interface SpotLine { row: number; col: number; text: string }

/** One cell each, in every font: Latin, Greek, Cyrillic, punctuation, and the signs for Enter and control keys. */
const ONE_CELL = /^[\n\x20-\x7e\u00a0-\u02ff\u0370-\u052f\u2010-\u2027\u2030-\u203a\u20ac\u23ce\u2400-\u241b]*$/;

/** The letters that may be drawn: those up to the first key that may not be shown. None of a text that is too long to show. */
export function lettersToDraw(view: Pick<TypingQueueView, 'visible' | 'pieces'>): string | null {
  const first = view.visible ? view.pieces[0] : undefined;
  if (!first || !('text' in first) || view.pieces.some((p) => 'more' in p)) return null;
  const { text, erased } = lettersOf(first.text);
  // A Backspace into what the program shows: its own letters would have to go, and only it can do that.
  return text && !erased && ONE_CELL.test(text) ? text : null;
}

/** The row the letters belong to. `rowText(row, col)`: what the window's own screen shows in that row, up to the column. */
export function rowOf(at: TypingPoint, rows: number, cols: number, rowText: (row: number, col: number) => string): number | null {
  if (at.rows !== rows || at.cols !== cols) return null;
  const same = (row: number) => rowText(row, at.col).trimEnd() === at.before.trimEnd();
  if (at.row < rows && same(at.row)) return at.row;
  // The screen has moved since. Its line says where it went, if no other looks like it.
  if (at.before.trim().length < 2) return null;
  let found: number | null = null;
  for (let row = 0; row < rows; row++) {
    if (!same(row)) continue;
    if (found !== null) return null;
    found = row;
  }
  return found;
}

/** The window's own copy of the screen. */
export interface ScreenNow { rows: number; cols: number; cursorRow: number; cursorCol: number; text(row: number, from: number, to: number): string }

/**
 * The letters typed ahead that the window's screen lacks, from the newest place it has reached; null when it has reached none of them.
 * `all`: it lacks nothing else that was typed. They end where the row does: how a program goes on from there, only it knows.
 */
export function aheadSpot(ahead: TypingAhead, screen: ScreenNow): { line: SpotLine | null; all: boolean } | null {
  for (const { at, text } of ahead.from) {
    const fits = text.slice(0, Math.max(0, at.cols - at.col - (at.box ? at.left : 0)));
    let row: number | null;
    let there = 0;
    if (at.box) {
      row = rowOf(at, screen.rows, screen.cols, (r, col) => screen.text(r, 0, col));
      if (row === null) continue;
      const shown = screen.text(row, at.col, at.col + fits.length);
      while (there < fits.length && shown[there] === fits[there]) there++;
    } else {
      // The shell writes at the terminal's own cursor. Whatever else moved it, these letters do not belong there. A terminal that
      // got lower or higher meanwhile keeps its line, so the rows are not compared.
      row = screen.cursorRow;
      there = screen.cursorCol - at.col;
      if (at.cols !== screen.cols || there < 0 || there > fits.length) continue;
      if (screen.text(row, 0, at.col).trimEnd() !== at.before.trimEnd()) continue;
      if (screen.text(row, at.col, at.col + there) !== fits.slice(0, there)) continue;
    }
    const rest = fits.slice(there);
    return { line: rest ? { row, col: at.col + there, text: rest } : null, all: ahead.all && fits === text };
  }
  return null;
}

/** The letters as the rows they take. More than fits below: the last of it, since that is what is being typed. */
export function linesOf(text: string, row: number, at: TypingPoint): SpotLine[] {
  const lines: SpotLine[] = [];
  let [r, c, line] = [row, at.col, ''];
  let from = c;
  const next = () => {
    lines.push({ row: r, col: from, text: line });
    [r, c, from, line] = [r + 1, at.left, at.left, ''];
  };
  for (const ch of text) {
    if (ch === '\n') { next(); continue; }
    if (c >= at.cols) next();
    line += ch;
    c++;
  }
  lines.push({ row: r, col: from, text: line });
  const over = lines.length - (at.rows - row);
  if (over <= 0) return lines;
  const kept = lines.slice(over).map((l) => ({ ...l, row: l.row - over }));
  kept[0] = { ...kept[0], text: `…${kept[0].text.slice(1)}` };
  return kept;
}
