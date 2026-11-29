import { describe, it, expect } from 'vitest';
import { pathsOnRow, type BufferLike } from './path-links';

/** A row of single-width cells; `wide` marks indexes that are a wide character followed by its empty half. */
function row(text: string, opts: { wrapped?: boolean; cols?: number; wide?: number[] } = {}) {
  type Cell = { getChars(): string; getWidth(): number };
  const cells: Cell[] = [];
  [...text].forEach((ch, i) => {
    if (opts.wide?.includes(i)) {
      cells.push({ getChars: () => ch, getWidth: () => 2 }, { getChars: () => '', getWidth: () => 0 });
    } else cells.push({ getChars: () => ch, getWidth: () => 1 });
  });
  while (cells.length < (opts.cols ?? 30)) cells.push({ getChars: () => '', getWidth: () => 1 });
  return { isWrapped: !!opts.wrapped, length: cells.length, getCell: (x: number) => cells[x] as never };
}
const buffer = (rows: ReturnType<typeof row>[]): BufferLike => ({ getLine: (y) => rows[y] });

describe('pathsOnRow', () => {
  it('finds a path on a row with its cells (1-based, end inclusive)', () => {
    const found = pathsOnRow(buffer([row('open /etc/hosts.conf now')]), 0);
    expect(found).toHaveLength(1);
    expect(found[0].path).toBe('/etc/hosts.conf');
    expect(found[0].range).toEqual({ start: { x: 6, y: 1 }, end: { x: 20, y: 1 } });
  });

  it('reads a soft-wrapped path as one link, from either row', () => {
    const b = buffer([row('x /home/me/work/pro', { cols: 19 }), row('ject/a.ts y', { wrapped: true, cols: 19 })]);
    for (const y of [0, 1]) {
      const found = pathsOnRow(b, y);
      expect(found.map((p) => p.path)).toEqual(['/home/me/work/project/a.ts']);
      expect(found[0].range).toEqual({ start: { x: 3, y: 1 }, end: { x: 9, y: 2 } });
    }
  });

  it('does not join a row the program ended with a newline', () => {
    const b = buffer([row('x /home/me/work/pro', { cols: 19 }), row('ject/a.ts y', { cols: 19 })]);
    expect(pathsOnRow(b, 0).map((p) => p.path)).toEqual(['/home/me/work/pro']);
    expect(pathsOnRow(b, 1).map((p) => p.path)).toEqual(['ject/a.ts']);
  });

  it('keeps the link on the path after a wide character', () => {
    const found = pathsOnRow(buffer([row('界 ~/notes.md', { wide: [0] })]), 0);
    expect(found[0].range).toEqual({ start: { x: 4, y: 1 }, end: { x: 13, y: 1 } });
  });

  it('ignores URLs and prose', () => {
    expect(pathsOnRow(buffer([row('https://a.io/b/c.ts and/or 1.2.3', { cols: 40 })]), 0)).toEqual([]);
  });
});
