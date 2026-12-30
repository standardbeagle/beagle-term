import { describe, expect, it } from 'vitest';
import { aheadSpot, lettersToDraw, linesOf, rowOf } from './typing-spot';
import type { TypingPoint } from './typing-queue';

const at = (over: Partial<TypingPoint> = {}): TypingPoint => ({ row: 2, col: 4, left: 2, cols: 10, rows: 5, before: '> ab', box: true, ...over });
const screen = (rows: string[]) => (row: number, col: number) => (rows[row] ?? '').padEnd(10).slice(0, col);

describe('where typed letters are drawn', () => {
  it('draws letters only, up to the first key that may not be shown', () => {
    const view = (...pieces: Parameters<typeof lettersToDraw>[0]['pieces']) => ({ visible: true, pieces });
    expect(lettersToDraw(view({ text: 'fix it' }, { hidden: 3 }))).toBe('fix it');
    expect(lettersToDraw(view({ hidden: 1 }, { text: 'abc' }))).toBeNull();
    expect(lettersToDraw(view({ text: 'the first letters of a long paste' }, { more: 9_000 }))).toBeNull();
    expect(lettersToDraw(view({ text: '\x7f\x7f' }))).toBeNull(); // takes back what the program shows
    expect(lettersToDraw(view({ text: '日本' }))).toBeNull(); // two cells each
    expect(lettersToDraw({ visible: false, pieces: [{ text: 'a' }] })).toBeNull();
  });

  it('finds the row by what stands before the letters, and gives up when that is not certain', () => {
    expect(rowOf(at(), 5, 10, screen(['', '', '> ab']))).toBe(2);
    expect(rowOf(at(), 5, 10, screen(['', '> ab', 'done']))).toBe(1); // scrolled by one
    expect(rowOf(at(), 5, 10, screen(['> ab', '> ab', 'done']))).toBeNull();
    expect(rowOf(at(), 5, 10, screen(['', '', 'other']))).toBeNull();
    expect(rowOf(at(), 5, 12, screen(['', '', '> ab']))).toBeNull(); // another width
    expect(rowOf(at({ before: '' }), 5, 10, screen(['', '', 'text']))).toBeNull();
  });

  it('wraps at the edge, goes on at the box, and shows the end of what does not fit', () => {
    expect(linesOf('cdefghijk\nl', 2, at())).toEqual([
      { row: 2, col: 4, text: 'cdefgh' }, { row: 3, col: 2, text: 'ijk' }, { row: 4, col: 2, text: 'l' }
    ]);
    expect(linesOf('cdefgh12345678end', 3, at())).toEqual([{ row: 3, col: 2, text: '…2345678' }, { row: 4, col: 2, text: 'end' }]);
  });

  describe('ahead of the program', () => {
    const shell = (col: number, before: string) => at({ row: 1, col, left: 0, before, box: false });
    const spot = (from: { at: TypingPoint; text: string }[], rows: string[], cursor: [number, number], size = [5, 10]) =>
      aheadSpot({ from, all: true, passing: false }, {
        rows: size[0], cols: size[1], cursorRow: cursor[0], cursorCol: cursor[1],
        text: (row, a, b) => (rows[row] ?? '').padEnd(size[1]).slice(a, b)
      });

    it('goes to the shell\'s cursor, behind what the screen has of it already', () => {
      const from = [{ at: shell(3, '$ a'), text: 'bc' }, { at: shell(2, '$'), text: 'abc' }];
      expect(spot(from, ['', '$ '], [1, 2])).toEqual({ line: { row: 1, col: 2, text: 'abc' }, all: true }); // the word came first
      expect(spot(from, ['', '$ a'], [1, 3])).toEqual({ line: { row: 1, col: 3, text: 'bc' }, all: true });
      expect(spot(from, ['', '$ abc'], [1, 5])).toEqual({ line: null, all: true });
      expect(spot(from, ['$ a'], [0, 3])).toEqual({ line: { row: 0, col: 3, text: 'bc' }, all: true }); // scrolled
      expect(spot([{ at: shell(2, '$'), text: 'git' }], ['', '$ git add'], [1, 3])).toEqual({ line: { row: 1, col: 3, text: 'it' }, all: true });
    });

    it('goes nowhere when something else moved the cursor or changed the screen', () => {
      const from = [{ at: shell(4, '$ ab'), text: 'e' }];
      expect(spot(from, ['', '$ abcd'], [1, 6])).toBeNull(); // another typed
      expect(spot(from, ['', '$ xb'], [1, 4])).toBeNull();
      expect(spot(from, [], [0, 0])).toBeNull(); // painted anew
      expect(spot(from, ['', '$ ab'], [1, 4], [5, 12])).toBeNull(); // another width
      expect(spot([{ at: shell(2, '$'), text: 'a' }], ['', '$ ab'], [1, 4])).toBeNull(); // the b is on its way out
    });

    it('stays at the shell\'s cursor when the terminal gets lower, and not when it gets narrower', () => {
      const from = [{ at: shell(4, '$ ab'), text: 'c' }];
      expect(spot(from, ['', '$ ab'], [1, 4], [4, 10])).toEqual({ line: { row: 1, col: 4, text: 'c' }, all: true });
      expect(spot(from, ['', '$ ab'], [1, 4], [5, 9])).toBeNull();
    });

    it('ends at the edge, and finds the row the shell went on in', () => {
      expect(spot([{ at: shell(8, '$ 123456'), text: 'xyz' }], ['', '$ 123456'], [1, 8])).toEqual({ line: { row: 1, col: 8, text: 'xy' }, all: false });
      const wrapped = [{ at: at({ row: 2, col: 0, left: 0, before: '', box: false }), text: 'z' }, { at: shell(8, '$ 123456'), text: 'xyz' }];
      expect(spot(wrapped, ['', '$ 123456'], [1, 8])!.line).toEqual({ row: 1, col: 8, text: 'xy' });
      expect(spot(wrapped, ['', '$ 123456xy'], [2, 0])).toEqual({ line: { row: 2, col: 0, text: 'z' }, all: true });
    });

    it('stays inside an agent\'s box, whose cursor is not the terminal\'s', () => {
      expect(spot([{ at: at(), text: 'cdefgh' }], ['', '', '> ab'], [4, 0])).toEqual({ line: { row: 2, col: 4, text: 'cdef' }, all: false });
      expect(spot([{ at: at(), text: 'cd' }], ['', '', '> abc'], [4, 0])).toEqual({ line: { row: 2, col: 5, text: 'd' }, all: true });
    });
  });
});
