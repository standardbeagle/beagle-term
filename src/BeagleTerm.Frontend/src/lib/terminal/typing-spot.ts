/**
 * Where typed letters that their program has not shown yet are drawn over its screen, or nowhere when that is not certain
 * (TypingAtCursor.svelte). Pure.
 */
import { lettersOf, type TypingPoint, type TypingQueueView } from './typing-queue';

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
