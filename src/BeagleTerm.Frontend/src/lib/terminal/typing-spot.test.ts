import { describe, expect, it } from 'vitest';
import { lettersToDraw, linesOf, rowOf } from './typing-spot';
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
});
