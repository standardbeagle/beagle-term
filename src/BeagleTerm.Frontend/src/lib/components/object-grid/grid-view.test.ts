import { describe, it, expect } from 'vitest';
import type { ColumnDef, ObjectData } from '$lib/types';
import {
  EMPTY_VIEW, applyView, cellText, groupRows, isDefaultView, nextSort, parseFilter, parseSortableNumber
} from './grid-view';

const columns: ColumnDef[] = [
  { name: 'Name', label: 'Name' },
  { name: 'Status', label: 'Status' },
  { name: 'WS', label: 'WS' }
];

function row(id: string, name: string, status: string, ws: string, wsRaw?: number): ObjectData {
  return {
    id, typeName: 'T', displayName: name, kind: 'generic',
    properties: { Name: name, Status: status, ...(wsRaw !== undefined ? { WS: wsRaw } : {}) },
    columns, columnValues: [name, status, ws]
  } as ObjectData;
}

const rows = [
  row('1', 'pwsh', 'Running', '120 MB'),
  row('2', 'code', 'Stopped', '1.5 GB'),
  row('3', 'node', 'Running', '80 MB'),
  row('4', 'Agent', 'Stopped', '')
];

describe('grid view', () => {
  it('leaves the command\'s rows alone by default', () => {
    expect(isDefaultView(EMPTY_VIEW)).toBe(true);
    expect(applyView(rows, columns, EMPTY_VIEW).map(r => r.id)).toEqual(['1', '2', '3', '4']);
  });

  it('filters on any cell, case-insensitively', () => {
    expect(applyView(rows, columns, { ...EMPTY_VIEW, filter: 'STOP' }).map(r => r.id)).toEqual(['2', '4']);
  });

  it('filters one column with Column:text', () => {
    expect(parseFilter('status:run', columns)).toEqual({ column: 'Status', text: 'run' });
    expect(applyView(rows, columns, { ...EMPTY_VIEW, filter: 'Name=o' }).map(r => r.id)).toEqual(['2', '3']);
    // Not a column: plain text.
    expect(parseFilter('nope:x', columns)).toEqual({ column: null, text: 'nope:x' });
  });

  it('sorts sizes as numbers, text naturally, and empty cells last', () => {
    const asc = applyView(rows, columns, { ...EMPTY_VIEW, sortBy: 'WS', sortDir: 'asc' }).map(r => r.id);
    expect(asc).toEqual(['3', '1', '2', '4']);
    const desc = applyView(rows, columns, { ...EMPTY_VIEW, sortBy: 'Name', sortDir: 'desc' }).map(r => r.id);
    expect(desc).toEqual(['1', '3', '2', '4']);
  });

  it('prefers a numeric property over its formatted cell', () => {
    const a = row('a', 'a', '', '9', 900);
    const b = row('b', 'b', '', '10', 100);
    expect(applyView([a, b], columns, { ...EMPTY_VIEW, sortBy: 'WS' }).map(r => r.id)).toEqual(['b', 'a']);
  });

  it('is stable: ties keep the command\'s order', () => {
    expect(applyView(rows, columns, { ...EMPTY_VIEW, sortBy: 'Status' }).map(r => r.id)).toEqual(['1', '3', '2', '4']);
  });

  it('groups by cell text in first-seen order', () => {
    const groups = groupRows(rows, 'Status');
    expect(groups.map(g => [g.key, g.rows.length])).toEqual([['Running', 2], ['Stopped', 2]]);
  });

  it('cycles a header through ascending, descending and the command\'s order', () => {
    let v = { ...EMPTY_VIEW };
    v = { ...v, ...nextSort(v, 'Name') };
    expect([v.sortBy, v.sortDir]).toEqual(['Name', 'asc']);
    v = { ...v, ...nextSort(v, 'Name') };
    expect([v.sortBy, v.sortDir]).toEqual(['Name', 'desc']);
    v = { ...v, ...nextSort(v, 'Name') };
    expect(v.sortBy).toBeNull();
  });

  it('reads sortable numbers', () => {
    expect(parseSortableNumber('1,024')).toBe(1024);
    expect(parseSortableNumber('2 KB')).toBe(2048);
    expect(parseSortableNumber('-3.5')).toBe(-3.5);
    expect(parseSortableNumber('v1.2')).toBeNull();
  });

  it('reads a cell by column identity, falling back to properties and the display name', () => {
    const odd = { id: 'x', typeName: 'T', displayName: 'shown', kind: 'generic', properties: { Extra: 5 }, columns: [], columnValues: [] } as unknown as ObjectData;
    expect(cellText(odd, { name: 'Extra' })).toBe('5');
    expect(cellText(odd, { name: 'Name' })).toBe('shown');
  });
});
