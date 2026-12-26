import { describe, it, expect } from 'vitest';
import { nextSort, readRows, sortRows, MAX_TABLE_ROWS } from './surface-table';

describe('readRows', () => {
  it('reads a plain record row as its cells, keyed by position', () => {
    expect(readRows([{ a: 1, b: 'x' }])).toEqual([{ key: '#0', cells: { a: 1, b: 'x' } }]);
  });

  it('reads the typed form a published widget sends, keyed by its id', () => {
    expect(readRows([{ id: 'inc-1', status: 'error', cells: { message: 'boom' } }, { id: 7, cells: {} }])).toEqual([
      { key: 'id:inc-1', id: 'inc-1', status: 'error', cells: { message: 'boom' } },
      { key: 'id:7', id: '7', status: undefined, cells: {} }
    ]);
  });

  it('drops a status it does not know, and never keys two rows alike', () => {
    const rows = readRows([{ id: 'x', status: 'exploded', cells: {} }, { id: 'x', cells: {} }]);
    expect(rows[0].status).toBeUndefined();
    expect(new Set(rows.map((r) => r.key)).size).toBe(2);
  });

  it('skips what is not a row and caps how many it reads', () => {
    expect(readRows([null, 3, 'x', [1]])).toEqual([]);
    expect(readRows('nope')).toEqual([]);
    expect(readRows(Array.from({ length: MAX_TABLE_ROWS + 10 }, () => ({ cells: {} })))).toHaveLength(MAX_TABLE_ROWS);
  });
});

describe('sorting by a heading', () => {
  const rows = readRows([
    { id: '0', cells: { size: '1.2 MB', name: 'pwsh 10' }, sort: { size: 1200000 } },
    { id: '1', cells: { size: '', name: 'Pwsh 9' } },
    { id: '2', cells: { size: '900 KB', name: 'bash' }, sort: { size: 900000 } },
  ]);
  const ids = (sort: Parameters<typeof sortRows>[1]) => sortRows(rows, sort).map((r) => r.id);

  it('uses what a cell stands for, and keeps an empty one last both ways', () => {
    expect(ids({ column: 'size', descending: false })).toEqual(['2', '0', '1']);
    expect(ids({ column: 'size', descending: true })).toEqual(['0', '2', '1']);
  });

  it('compares text as a person does: numbers in it by value, case aside', () => {
    expect(ids({ column: 'name', descending: false })).toEqual(['2', '1', '0']);
    expect(ids(null)).toEqual(['0', '1', '2']);
  });

  it('goes up, down, then back to the order the rows came in', () => {
    const up = nextSort(null, 'size');
    expect(up).toEqual({ column: 'size', descending: false });
    expect(nextSort(up, 'size')).toEqual({ column: 'size', descending: true });
    expect(nextSort(nextSort(up, 'size'), 'size')).toBeNull();
    expect(nextSort(up, 'name')).toEqual({ column: 'name', descending: false });
  });
});
