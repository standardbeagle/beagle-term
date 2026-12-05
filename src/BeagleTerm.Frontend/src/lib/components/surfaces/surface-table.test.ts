import { describe, it, expect } from 'vitest';
import { readRows, MAX_TABLE_ROWS } from './surface-table';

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
