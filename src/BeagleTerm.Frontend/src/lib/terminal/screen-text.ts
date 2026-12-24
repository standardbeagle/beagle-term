/**
 * A finished terminal block as text: the rows of its buffer as styled runs.
 *
 * A terminal is drawn on a canvas, which the browser cannot select into, so a drag across blocks could not take
 * part of one block's output and part of the next. A block whose program has exited never changes again, so it
 * is shown as this text instead (InlinePtyTerminal), and selecting and copying it is the browser's own: what is
 * highlighted is what is copied.
 *
 * Pure: reads the parts of xterm's buffer API it needs, so it is tested without the emulator (AGENTS.md: no unit
 * test may import `@xterm/xterm`).
 */

import { urlsIn } from '$lib/utils/link-scan';
import { findPaths, type PathMatch } from '$lib/utils/agent-path-links';

export interface CellLike {
  getWidth(): number;
  getChars(): string;
  getFgColor(): number;
  getBgColor(): number;
  isFgRGB(): boolean;
  isBgRGB(): boolean;
  isFgPalette(): boolean;
  isBgPalette(): boolean;
  isBold(): number;
  isItalic(): number;
  isDim(): number;
  isUnderline(): number;
  isInverse(): number;
  isInvisible(): number;
  isStrikethrough(): number;
}

export interface LineLike {
  readonly length: number;
  /** Continues the row above: the terminal wrapped a line that was too long for it. */
  readonly isWrapped: boolean;
  /** xterm fills `reuse` when given one, rather than allocating a cell per call. */
  getCell(x: number, reuse?: CellLike): CellLike | undefined;
}

export interface ScreenBufferLike {
  readonly length: number;
  getLine(y: number): LineLike | undefined;
}

/** The colours a theme gives the terminal: the 16 ANSI names, plus foreground and background. */
export interface ScreenTheme {
  foreground?: string;
  background?: string;
  black?: string; red?: string; green?: string; yellow?: string;
  blue?: string; magenta?: string; cyan?: string; white?: string;
  brightBlack?: string; brightRed?: string; brightGreen?: string; brightYellow?: string;
  brightBlue?: string; brightMagenta?: string; brightCyan?: string; brightWhite?: string;
}

export interface TextRun {
  text: string;
  /** Inline CSS for the run, empty when it is plain. */
  style: string;
  /** The web address this run is part of. */
  href?: string;
  /** The file path this run is part of (agent-path-links.ts), when it is not a web address. */
  path?: PathMatch;
}

export interface ScreenRow {
  runs: TextRun[];
  /**
   * The terminal wrapped this row onto the one above it. It is still drawn on a row of its own, but the break
   * before it is not the program's, so a copy rejoins it (block-copy.ts).
   */
  wrapped: boolean;
}

const ANSI_NAMES = [
  'black', 'red', 'green', 'yellow', 'blue', 'magenta', 'cyan', 'white',
  'brightBlack', 'brightRed', 'brightGreen', 'brightYellow', 'brightBlue', 'brightMagenta', 'brightCyan', 'brightWhite',
] as const;

/** xterm's own defaults, for a theme that leaves a colour out. */
const ANSI_DEFAULTS = [
  '#2e3436', '#cc0000', '#4e9a06', '#c4a000', '#3465a4', '#75507b', '#06989a', '#d3d7cf',
  '#555753', '#ef2929', '#8ae234', '#fce94f', '#729fcf', '#ad7fa8', '#34e2e2', '#eeeeec',
];

const hex = (n: number) => n.toString(16).padStart(2, '0');

/** The colour of a 256-colour palette index under `theme`: the 16 named colours, the 6x6x6 cube, the greys. */
export function paletteColor(index: number, theme: ScreenTheme): string {
  if (index < 16) return theme[ANSI_NAMES[index]] ?? ANSI_DEFAULTS[index];
  if (index < 232) {
    const i = index - 16;
    const level = (v: number) => (v === 0 ? 0 : 55 + v * 40);
    return `#${hex(level(Math.floor(i / 36)))}${hex(level(Math.floor(i / 6) % 6))}${hex(level(i % 6))}`;
  }
  const grey = 8 + (index - 232) * 10;
  return `#${hex(grey)}${hex(grey)}${hex(grey)}`;
}

function cellColor(rgb: boolean, palette: boolean, value: number, theme: ScreenTheme, bright: boolean): string | null {
  if (rgb) return `#${(value & 0xffffff).toString(16).padStart(6, '0')}`;
  if (palette) return paletteColor(bright && value < 8 ? value + 8 : value, theme);
  return null;
}

/** The inline style a cell's attributes come to. Bold in a basic colour is drawn bright, as xterm does. */
export function cellStyle(cell: CellLike, theme: ScreenTheme): string {
  let fg = cellColor(cell.isFgRGB(), cell.isFgPalette(), cell.getFgColor(), theme, !!cell.isBold());
  let bg = cellColor(cell.isBgRGB(), cell.isBgPalette(), cell.getBgColor(), theme, false);
  if (cell.isInverse()) {
    [fg, bg] = [bg ?? theme.background ?? '#000000', fg ?? theme.foreground ?? '#ffffff'];
  }
  const parts: string[] = [];
  if (cell.isInvisible()) parts.push('color:transparent');
  // Dim halves the text's colour, never the background's (an opacity would fade both).
  else if (cell.isDim()) parts.push(`color:color-mix(in srgb, ${fg ?? 'currentColor'} 50%, transparent)`);
  else if (fg) parts.push(`color:${fg}`);
  if (bg) parts.push(`background:${bg}`);
  if (cell.isBold()) parts.push('font-weight:bold');
  if (cell.isItalic()) parts.push('font-style:italic');
  const lines = [cell.isUnderline() ? 'underline' : '', cell.isStrikethrough() ? 'line-through' : ''].filter(Boolean);
  if (lines.length) parts.push(`text-decoration:${lines.join(' ')}`);
  return parts.join(';');
}

type LinkSpan = { start: number; end: number; href?: string; path?: PathMatch };

/**
 * Where each web address sits in `text`, found the way the keyboard's link picker finds them
 * (link-scan.ts), then each file path the live terminal links (path-links.ts) that is not inside one.
 */
function linkSpans(text: string): LinkSpan[] {
  const spans: LinkSpan[] = [];
  let from = 0;
  for (const href of urlsIn(text)) {
    const start = text.indexOf(href, from);
    if (start < 0) continue;
    spans.push({ start, end: start + href.length, href });
    from = start + href.length;
  }
  if (!/[/\\.]/.test(text)) return spans;
  const urls = spans.slice();
  for (const path of findPaths(text)) {
    if (urls.some((u) => path.start < u.end && path.end > u.start)) continue;
    spans.push({ start: path.start, end: path.end, path });
  }
  return spans.sort((a, b) => a.start - b.start);
}

/**
 * Splits runs so each web address is runs of its own, carrying the address. Returns the pieces of each input
 * run, so runs from several rows can be scanned as one line and handed back to their rows.
 */
function linkPieces(runs: TextRun[]): TextRun[][] {
  const links = linkSpans(runs.map((r) => r.text).join(''));
  if (links.length === 0) return runs.map((r) => [r]);
  const out: TextRun[][] = [];
  let at = 0;
  for (const run of runs) {
    const pieces: TextRun[] = [];
    const runEnd = at + run.text.length;
    let pos = at;
    while (pos < runEnd) {
      const link = links.find((l) => pos >= l.start && pos < l.end);
      const nextStart = links.find((l) => l.start > pos)?.start ?? runEnd;
      const end = Math.min(link ? link.end : nextStart, runEnd);
      pieces.push({
        text: run.text.slice(pos - at, end - at), style: run.style,
        ...(link?.href ? { href: link.href } : {}), ...(link?.path ? { path: link.path } : {})
      });
      pos = end;
    }
    out.push(pieces);
    at = runEnd;
  }
  return out;
}

/** Splits a row's runs so each web address is runs of its own, carrying the address. */
export function linkRuns(runs: TextRun[]): TextRun[] {
  return linkPieces(runs).flat();
}

function rowRuns(line: LineLike | undefined, theme: ScreenTheme, reuse: { cell?: CellLike }): TextRun[] {
  const runs: TextRun[] = [];
  if (!line) return runs;
  for (let x = 0; x < line.length; x++) {
    const cell = line.getCell(x, reuse.cell);
    if (!cell) continue;
    reuse.cell = cell;
    // The second half of a wide character has no text of its own.
    if (cell.getWidth() === 0) continue;
    const text = cell.getChars() || ' ';
    const style = cellStyle(cell, theme);
    const last = runs[runs.length - 1];
    if (last && last.style === style) last.text += text;
    else runs.push({ text, style });
  }
  return runs;
}

/** Drops a row's trailing blanks: plain spaces carry nothing, a coloured background does. */
function trimTrailing(runs: TextRun[]): void {
  while (runs.length > 0) {
    const last = runs[runs.length - 1];
    if (last.style.includes('background')) return;
    const trimmed = last.text.replace(/ +$/, '');
    if (trimmed) { last.text = trimmed; return; }
    runs.pop();
  }
}

/**
 * The buffer's rows as styled runs, trailing blank rows dropped and each row's trailing blanks trimmed — the
 * rows the block shows, one per terminal row, so it reads as the terminal did. A row the terminal wrapped onto
 * the next keeps its blanks (they are text in the middle of the line), and an address that wraps across rows is
 * one link on both.
 */
export function screenRuns(buffer: ScreenBufferLike, theme: ScreenTheme): ScreenRow[] {
  const reuse: { cell?: CellLike } = {};
  const rows: ScreenRow[] = [];
  for (let y = 0; y < buffer.length; y++) {
    const line = buffer.getLine(y);
    rows.push({ runs: rowRuns(line, theme, reuse), wrapped: rows.length > 0 && !!line?.isWrapped });
  }
  for (let y = 0; y < rows.length; y++) {
    if (!rows[y + 1]?.wrapped) trimTrailing(rows[y].runs);
  }
  while (rows.length > 0 && rows[rows.length - 1].runs.length === 0) rows.pop();

  // Addresses are found per logical line — a row and the rows wrapped onto it — then handed back row by row.
  for (let start = 0; start < rows.length;) {
    let end = start + 1;
    while (end < rows.length && rows[end].wrapped) end++;
    const group = rows.slice(start, end);
    const pieces = linkPieces(group.flatMap((r) => r.runs));
    let i = 0;
    for (const row of group) {
      const count = row.runs.length;
      row.runs = pieces.slice(i, i + count).flat();
      i += count;
    }
    start = end;
  }
  return rows;
}

/** A stretch of the block's text drawn as one node. */
export interface TextPiece extends TextRun {
  /** The break the terminal made by wrapping a row: no text of the program's (ScreenRow.wrapped). */
  wrap?: boolean;
}

/**
 * The rows as the fewest pieces that draw them: plain text runs on across rows, breaks included, so a plain log of
 * 5,000 lines is one text node and not several per line.
 */
export function textPieces(rows: ScreenRow[]): TextPiece[] {
  const pieces: TextPiece[] = [];
  let plain = '';
  const flush = () => {
    if (plain) pieces.push({ text: plain, style: '' });
    plain = '';
  };
  rows.forEach((row, i) => {
    if (i > 0 && row.wrapped) {
      flush();
      pieces.push({ text: '\n', style: '', wrap: true });
    } else if (i > 0) plain += '\n';
    for (const run of row.runs) {
      if (run.href || run.path || run.style) {
        flush();
        pieces.push(run);
      } else plain += run.text;
    }
  });
  flush();
  return pieces;
}
