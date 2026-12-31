import { describe, it, expect } from 'vitest';
import type { ColumnDef, ObjectData } from '$lib/types';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';
import {
  EMPTY_VIEW, applyView, cellText, cellTitle, detailValue, groupRows, isDefaultView, nextSort, parseFilter, parseSortableNumber,
  tableColumns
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
  it('a script\'s rows of different shapes each have their columns', () => {
    const shape = (...names: string[]) => ({ ...row('x', 'x', '', ''), columns: names.map(name => ({ name, label: name })) }) as ObjectData;
    expect(tableColumns([shape('A'), shape('B', 'A')]).map(c => c.name)).toEqual(['A', 'B']);
    const wide = Array.from({ length: 40 }, (_, i) => shape(`P${i}`));
    expect(tableColumns(wide)).toHaveLength(16);
    expect(tableColumns([{ ...shape('Name'), kind: 'process' }, shape('B')]).map(c => c.name)).toEqual(['Name']);
    expect(tableColumns([])).toEqual([]);
  });

  it('a row\'s details show a long text and a list whole', () => {
    expect(detailValue('x'.repeat(80))).toHaveLength(80);
    expect(detailValue(['a', 'b'])).toBe('a, b');
  });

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

describe('the reader\'s own formats', () => {
  const file = (id: string, at: string, length: number) => ({
    id, typeName: 'System.IO.FileInfo', displayName: id, kind: 'fileInfo',
    properties: { LastWriteTime: at, Length: length },
    columns: [{ name: 'LastWriteTime', label: 'LastWriteTime' }, { name: 'Length', label: 'Length' }],
    columnValues: ['12/18/2026 8:14 PM', '1,234,567']
  }) as unknown as ObjectData;
  const cell = (o: ObjectData, name: string) => cellText(o, { name });

  it('writes a file\'s time and size for the reader, not the host', () => {
    useFormats({ locale: 'de-DE', timeZone: 'Asia/Kolkata', hourCycle: 'h23', firstDay: 1 });
    const f = file('a', '2026-12-18T20:14:00.0000000Z', 1234567);
    expect(cell(f, 'LastWriteTime')).toMatch(/19\. Dez\. 2026.*01:44/);
    expect(cell(f, 'Length')).toBe('1.234.567');
    useFormats(resolveFormats());
  });

  it('keeps the host\'s text for a time that names no zone', () => {
    expect(cell(file('a', '2026-12-18T20:14:00.0000000', 1), 'LastWriteTime')).toBe('12/18/2026 8:14 PM');
  });

  it('says the seconds, the zone and the command\'s own value, and finds a row by either', () => {
    useFormats({ locale: 'en-US', timeZone: 'America/Chicago', hourCycle: 'h12', firstDay: 0 });
    const f = file('a', '2026-12-18T20:14:07Z', 1);
    expect(cell(f, 'LastWriteTime')).toContain('2:14:07');
    expect(cellTitle(f, { name: 'LastWriteTime' })).toMatch(/CST\n2026-12-18T20:14:07Z$/);
    expect(cellTitle(f, { name: 'Length' })).toBeUndefined();
    for (const filter of ['2026-12-18', 'Dec 18', 'LastWriteTime:20:14:07']) expect(applyView([f], f.columns!, { ...EMPTY_VIEW, filter })).toHaveLength(1);
    expect(applyView([f], f.columns!, { ...EMPTY_VIEW, filter: '2026-12-19' })).toHaveLength(0);
    useFormats(resolveFormats());
  });

  it('sorts times as moments', () => {
    const files = [file('new', '2026-12-18T20:14:00Z', 1), file('old', '2026-02-01T09:00:00+01:00', 1), file('mid', '2026-11-30T00:00:00Z', 1)];
    expect(applyView(files, files[0].columns!, { ...EMPTY_VIEW, sortBy: 'LastWriteTime' }).map(f => f.id)).toEqual(['old', 'mid', 'new']);
  });
});
