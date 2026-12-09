import { describe, it, expect } from 'vitest';
import {
  DEFAULT_DOCK_COLUMNS,
  MAX_DOCK_COLUMNS,
  findColumn,
  newColumnId,
  parseDockColumns,
  resolveColumnId,
  withColumnAdded,
  withColumnMoved,
  withColumnRemoved,
  withColumnType
} from './dock-columns';

describe('dock-columns', () => {
  const two = [{ id: 'main', type: 'preview' as const }, { id: 'icons', type: 'compact' as const }];

  it('parses what a row carries and drops what is not a column', () => {
    expect(parseDockColumns(undefined)).toBeNull();
    expect(parseDockColumns([])).toBeNull();
    expect(parseDockColumns([{ id: 'a', type: 'preview' }, { id: 'a', type: 'compact' }, { id: 'b', type: 'huge' }, 7, { id: '', type: 'preview' }]))
      .toEqual([{ id: 'a', type: 'preview' }]);
  });

  it('a placement with no column, or one that is gone, is in the first column', () => {
    expect(resolveColumnId(two, 'icons')).toBe('icons');
    expect(resolveColumnId(two, null)).toBe('main');
    expect(resolveColumnId(two, 'gone')).toBe('main');
    expect(resolveColumnId([], undefined)).toBe(DEFAULT_DOCK_COLUMNS[0].id);
  });

  it('adds up to the limit, keeps the last column, retypes and moves', () => {
    expect(withColumnAdded(two, 'preview', 'x')).toEqual([...two, { id: 'x', type: 'preview' }]);
    const full = Array.from({ length: MAX_DOCK_COLUMNS }, (_, i) => ({ id: `c${i}`, type: 'preview' as const }));
    expect(withColumnAdded(full, 'compact')).toBeNull();
    expect(withColumnRemoved(two, 'icons')).toEqual([two[0]]);
    expect(withColumnRemoved([two[0]], 'main')).toBeNull();
    expect(withColumnType(two, 'main', 'compact')![0].type).toBe('compact');
    expect(withColumnType(two, 'main', 'preview')).toBeNull();
    expect(withColumnMoved(two, 'icons', -1)!.map((c) => c.id)).toEqual(['icons', 'main']);
    expect(withColumnMoved(two, 'main', -1)).toBeNull();
  });

  it('mints an id no column has, in the daemon\'s id alphabet', () => {
    const ids = ['aaa', 'aaa', 'bbb'];
    const id = newColumnId([{ id: 'c-aaa', type: 'preview' }], () => ids.shift()!);
    expect(id).toBe('c-bbb');
    expect(id).toMatch(/^[A-Za-z0-9_-]{1,32}$/);
  });

  it('finds a column by id, 1-based position or type, as the daemon does', () => {
    expect(findColumn(two, 'icons')?.id).toBe('icons');
    expect(findColumn(two, '2')?.id).toBe('icons');
    expect(findColumn(two, 'Compact')?.id).toBe('icons');
    expect(findColumn(two, '3')).toBeNull();
    expect(findColumn(two, 'nope')).toBeNull();
    expect(findColumn([], 'preview')?.id).toBe('main');
  });
});
