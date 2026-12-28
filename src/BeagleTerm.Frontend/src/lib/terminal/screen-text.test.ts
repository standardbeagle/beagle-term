import { describe, it, expect } from 'vitest';
import { cellStyle, linkRuns, paletteColor, screenRuns, textPieces, type CellLike, type ScreenBufferLike } from './screen-text';

/** A cell's attributes, the way a test spells them. */
interface Attrs {
  fg?: number | 'default';
  bg?: number | 'default';
  fgRgb?: number;
  bgRgb?: number;
  bold?: boolean;
  italic?: boolean;
  dim?: boolean;
  underline?: boolean;
  inverse?: boolean;
  invisible?: boolean;
  strike?: boolean;
  width?: number;
}

function cell(chars: string, a: Attrs = {}): CellLike {
  const fgPalette = typeof a.fg === 'number';
  const bgPalette = typeof a.bg === 'number';
  return {
    getWidth: () => a.width ?? 1,
    getChars: () => chars,
    getFgColor: () => (a.fgRgb ?? (fgPalette ? (a.fg as number) : 0)),
    getBgColor: () => (a.bgRgb ?? (bgPalette ? (a.bg as number) : 0)),
    isFgRGB: () => a.fgRgb !== undefined,
    isBgRGB: () => a.bgRgb !== undefined,
    isFgPalette: () => fgPalette,
    isBgPalette: () => bgPalette,
    isBold: () => (a.bold ? 1 : 0),
    isItalic: () => (a.italic ? 1 : 0),
    isDim: () => (a.dim ? 1 : 0),
    isUnderline: () => (a.underline ? 1 : 0),
    isInverse: () => (a.inverse ? 1 : 0),
    isInvisible: () => (a.invisible ? 1 : 0),
    isStrikethrough: () => (a.strike ? 1 : 0),
  };
}

/** A row from plain text, padded with blank cells to `cols` (a terminal row is always full width). */
function row(text: string | CellLike[], opts: { wrapped?: boolean; cols?: number } = {}) {
  const cells = typeof text === 'string' ? [...text].map((c) => cell(c)) : [...text];
  while (cells.length < (opts.cols ?? 20)) cells.push(cell(''));
  return { length: cells.length, isWrapped: !!opts.wrapped, getCell: (x: number) => cells[x] };
}

function buffer(rows: ReturnType<typeof row>[]): ScreenBufferLike {
  return { length: rows.length, getLine: (y) => rows[y] };
}

const theme = { foreground: '#ddd', background: '#111', red: '#f00', brightRed: '#f88' };
const texts = (rows: ReturnType<typeof screenRuns>) => rows.map((r) => r.runs.map((run) => run.text).join(''));

describe('paletteColor', () => {
  it('takes the 16 named colours from the theme, and xterm\'s own for one it leaves out', () => {
    expect(paletteColor(1, theme)).toBe('#f00');
    expect(paletteColor(9, theme)).toBe('#f88');
    expect(paletteColor(2, theme)).toBe('#4e9a06');
  });

  it('computes the 6x6x6 cube and the grey ramp', () => {
    expect(paletteColor(16, theme)).toBe('#000000');
    expect(paletteColor(196, theme)).toBe('#ff0000');
    expect(paletteColor(21, theme)).toBe('#0000ff');
    expect(paletteColor(110, theme)).toBe('#87afd7');
    expect(paletteColor(231, theme)).toBe('#ffffff');
    expect(paletteColor(232, theme)).toBe('#080808');
    expect(paletteColor(255, theme)).toBe('#eeeeee');
  });
});

describe('cellStyle', () => {
  it('is empty for a plain cell', () => {
    expect(cellStyle(cell('a'), theme)).toBe('');
  });

  it('draws bold in a basic colour bright, as xterm does, but not a cube colour', () => {
    expect(cellStyle(cell('a', { fg: 1, bold: true }), theme)).toBe('color:#f88;font-weight:bold');
    expect(cellStyle(cell('a', { fg: 196, bold: true }), theme)).toBe('color:#ff0000;font-weight:bold');
  });

  it('reads true colour', () => {
    expect(cellStyle(cell('a', { fgRgb: 0x00ff7f, bgRgb: 0x000001 }), theme)).toBe('color:#00ff7f;background:#000001');
  });

  it('swaps the colours of an inverse cell, defaults included', () => {
    expect(cellStyle(cell('a', { inverse: true }), theme)).toBe('color:#111;background:#ddd');
    expect(cellStyle(cell('a', { inverse: true, fg: 1 }), theme)).toBe('color:#111;background:#f00');
  });

  it('dims the text, not its background', () => {
    expect(cellStyle(cell('a', { dim: true, fg: 1, bg: 0 }), theme))
      .toBe('color:color-mix(in srgb, #f00 50%, transparent);background:#2e3436');
    expect(cellStyle(cell('a', { dim: true }), theme)).toBe('color:color-mix(in srgb, currentColor 50%, transparent)');
  });

  it('hides invisible text and draws its decorations', () => {
    expect(cellStyle(cell('a', { invisible: true, fg: 1 }), theme)).toBe('color:transparent');
    expect(cellStyle(cell('a', { underline: true, strike: true, italic: true }), theme))
      .toBe('font-style:italic;text-decoration:underline line-through');
  });
});

describe('linkRuns', () => {
  it('splits a web address out of the runs around it, across a style change', () => {
    const runs = linkRuns([
      { text: 'see https://exa', style: '' },
      { text: 'mple.com/x. done', style: 'color:#f00' },
    ]);
    expect(runs).toEqual([
      { text: 'see ', style: '' },
      { text: 'https://exa', style: '', href: 'https://example.com/x' },
      { text: 'mple.com/x', style: 'color:#f00', href: 'https://example.com/x' },
      { text: '. done', style: 'color:#f00' },
    ]);
  });

  it('leaves runs with no address as they are', () => {
    const runs = [{ text: 'plain', style: '' }];
    expect(linkRuns(runs)).toEqual(runs);
  });
});

describe('screenRuns', () => {
  it('gives one row per terminal row, trailing blanks and blank rows dropped', () => {
    const rows = screenRuns(buffer([row('$ ls'), row('a  b'), row(''), row('')]), theme);
    expect(texts(rows)).toEqual(['$ ls', 'a  b']);
    expect(rows.every((r) => !r.wrapped)).toBe(true);
  });

  it('keeps a blank row between output, and trailing blanks that carry a background', () => {
    const rows = screenRuns(buffer([row('one'), row(''), row([cell('x'), cell(' ', { bg: 1 }), cell(' ', { bg: 1 })])]), theme);
    expect(texts(rows)).toEqual(['one', '', 'x  ']);
    expect(rows[2].runs[1]).toEqual({ text: '  ', style: 'background:#f00' });
  });

  it('merges cells of one style into a run and starts a new run where the style changes', () => {
    const rows = screenRuns(buffer([row([cell('o', { fg: 1 }), cell('k', { fg: 1 }), cell(' '), cell('!')])]), theme);
    expect(rows[0].runs).toEqual([{ text: 'ok', style: 'color:#f00' }, { text: ' !', style: '' }]);
  });

  it('skips the second half of a wide character', () => {
    const rows = screenRuns(buffer([row([cell('日', { width: 2 }), cell('', { width: 0 }), cell('本', { width: 2 }), cell('', { width: 0 })])]), theme);
    expect(texts(rows)).toEqual(['日本']);
  });

  it('marks a wrapped row, keeps the blanks at the wrap, and links an address across it', () => {
    const rows = screenRuns(buffer([
      row('go to  ', { cols: 7 }),
      row('https:/', { cols: 7, wrapped: true }),
      row('/a.io/x', { cols: 7, wrapped: true }),
      row(' ok', { cols: 7 }),
    ]), theme);
    expect(texts(rows)).toEqual(['go to  ', 'https:/', '/a.io/x', ' ok']);
    expect(rows.map((r) => r.wrapped)).toEqual([false, true, true, false]);
    expect(rows[1].runs).toEqual([{ text: 'https:/', style: '', href: 'https://a.io/x' }]);
    expect(rows[2].runs).toEqual([{ text: '/a.io/x', style: '', href: 'https://a.io/x' }]);
    expect(rows[3].runs).toEqual([{ text: ' ok', style: '' }]);
  });

  it('never marks the first row wrapped, even when its line began in evicted scrollback', () => {
    const rows = screenRuns(buffer([row('tail', { wrapped: true })]), theme);
    expect(rows[0].wrapped).toBe(false);
  });

  it('is empty for an empty buffer, and tolerates missing lines', () => {
    expect(screenRuns(buffer([]), theme)).toEqual([]);
    expect(screenRuns({ length: 2, getLine: () => undefined }, theme)).toEqual([]);
  });
});

describe('linkRuns: file paths', () => {
  it('makes a printed path its own run carrying the path, and leaves a URL a URL', () => {
    const runs = linkRuns([{ text: 'see /work/out/promo/ and https://a.io/x/y.ts', style: '' }]);
    expect(runs).toEqual([
      { text: 'see ', style: '' },
      { text: '/work/out/promo/', style: '', path: { start: 4, end: 20, path: '/work/out/promo/' } },
      { text: ' and ', style: '' },
      { text: 'https://a.io/x/y.ts', style: '', href: 'https://a.io/x/y.ts' }
    ]);
  });

  it('keeps the line number of a file reference', () => {
    const runs = linkRuns([{ text: 'at src/lib/foo.ts:12', style: '' }]);
    expect(runs[1]).toEqual({ text: 'src/lib/foo.ts:12', style: '', path: { start: 3, end: 20, path: 'src/lib/foo.ts', line: 12 } });
  });

  it('links nothing in prose', () => {
    expect(linkRuns([{ text: 'and/or v1.2.3 Node.js', style: '' }])).toEqual([{ text: 'and/or v1.2.3 Node.js', style: '' }]);
  });
});

describe('textPieces', () => {
  it('draws a plain log as one piece, however many lines it has', () => {
    const rows = screenRuns(buffer(Array.from({ length: 500 }, (_, i) => row(`line ${i}`))), theme);
    expect(textPieces(rows)).toEqual([{ text: Array.from({ length: 500 }, (_, i) => `line ${i}`).join('\n'), style: '' }]);
  });

  it('keeps styled runs, links and wrapped breaks as pieces of their own, and every character in order', () => {
    const rows = screenRuns(buffer([
      row('plain'),
      row([...'red'].map((c) => cell(c, { fg: 1 }))),
      row('see https://a.example/x', { cols: 23 }),
      row('yz on', { wrapped: true }),
      row(''),
      row('end'),
    ]), theme);
    const pieces = textPieces(rows);
    expect(pieces.map((p) => p.text).join('')).toBe(texts(rows).join('\n'));
    expect(pieces.map((p) => [p.text, p.wrap ? 'wrap' : p.href ? 'link' : p.style ? 'styled' : 'plain'])).toEqual([
      ['plain\n', 'plain'], ['red', 'styled'], ['\nsee ', 'plain'], ['https://a.example/x', 'link'],
      ['\n', 'wrap'], ['yz', 'link'], [' on\n\nend', 'plain'],
    ]);
  });
});
