/**
 * The two-way grid's view of a result: filter, sort and group, all inline and all on the rows the page already
 * holds (nothing re-runs). Pure, so the table and its tests share one definition of what a cell "says".
 */
import { compareNames, count, stamp, full } from '$lib/utils/formats.svelte';
import type { ColumnDef, ObjectData } from '$lib/types';

export type SortDir = 'asc' | 'desc';

export interface GridView {
  /** Column name, or null for the command's own order. */
  sortBy: string | null;
  sortDir: SortDir;
  /** Free text, or `Column:text` / `Column=text` to look in one column. Case-insensitive. */
  filter: string;
  /** Column name to group by, or null. */
  groupBy: string | null;
}

export const EMPTY_VIEW: GridView = { sortBy: null, sortDir: 'asc', filter: '', groupBy: null };

export function isDefaultView(view: GridView): boolean {
  return view.sortBy === null && view.filter.trim() === '' && view.groupBy === null;
}

/** A property value as one line of cell text (the table's own formatting). */
export function formatCellValue(value: unknown): string {
  if (value === null || value === undefined) return '';
  if (typeof value === 'string') return value.length > 50 ? value.substring(0, 50) + '...' : value;
  if (Array.isArray(value)) return `[${value.length}]`;
  if (typeof value === 'object') return '{...}';
  return String(value);
}

/** A property in a row's details: whole, because a cell may have cut it. */
export function detailValue(value: unknown): string {
  if (typeof value === 'string') return value;
  if (Array.isArray(value)) return value.map(v => (v !== null && typeof v === 'object' ? '{...}' : String(v ?? ''))).join(', ');
  return formatCellValue(value);
}

/** An ISO instant that names its zone. Without one ("2026-12-18T14:14:00") nobody knows which moment it is. */
const INSTANT = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})$/;

/** The moment a property holds, or null. */
function instantOf(value: unknown): number | null {
  if (typeof value !== 'string' || !INSTANT.test(value)) return null;
  const at = Date.parse(value);
  return Number.isNaN(at) ? null : at;
}

/** What the reader's own formats make of a property. The host's text for the cell is in the host's. */
function ownText(obj: ObjectData, col: string): string | null {
  const prop = obj.properties?.[col];
  const at = instantOf(prop);
  if (at !== null) return stamp(at, true);
  if (typeof prop !== 'number') return null;
  if (col === 'Length' && obj.kind === 'fileInfo') return count(prop);
  if (col === 'CPU' && obj.kind === 'process') return count(prop, 2);
  return null;
}

/** Headings a table of rows of different shapes has at most: the host's own bound for one row. */
const MAX_MIXED_COLUMNS = 16;

/**
 * A table's headings: the first row's, and for objects a script made, whose shape can change from row to row, those
 * the later rows add. By the first row alone, a row that shares none of its names was blank.
 */
export function tableColumns(objects: readonly ObjectData[]): ColumnDef[] {
  const first = objects[0]?.columns ?? [];
  if (first.length === 0 || objects[0].kind !== 'generic') return first;
  const names = new Set(first.map(c => c.name));
  const added: ColumnDef[] = [];
  for (const obj of objects) {
    for (const col of obj.columns ?? []) {
      if (names.has(col.name)) continue;
      if (names.size >= MAX_MIXED_COLUMNS) return [...first, ...added];
      names.add(col.name);
      added.push(col);
    }
  }
  return added.length ? [...first, ...added] : first;
}

/**
 * The value for a header column on a row, by COLUMN IDENTITY, not grid position: a row's own columns, then its
 * property bag, then (for Name) its display name. Children can carry a different schema than the root listing.
 */
export function cellText(obj: ObjectData, col: Pick<ColumnDef, 'name'>): string {
  const own = ownText(obj, col.name);
  if (own !== null) return own;
  const cols = obj.columns;
  if (cols && cols.length) {
    const idx = cols.findIndex(c => c.name === col.name);
    if (idx >= 0) return obj.columnValues?.[idx] ?? '';
  }
  const prop = obj.properties?.[col.name];
  if (prop != null) return formatCellValue(prop);
  if (col.name === 'Name') return obj.displayName ?? '';
  return '';
}

/** What a cell that shows a moment says on hover: its zone, and the command's own value. */
export function cellTitle(obj: ObjectData, col: Pick<ColumnDef, 'name'>): string | undefined {
  const prop = obj.properties?.[col.name];
  const at = instantOf(prop);
  return at === null ? undefined : `${full(at)}\n${prop}`;
}

/** What a filter looks in: the cell, and a moment's own value ("2026-12-18"). */
function searchText(obj: ObjectData, col: Pick<ColumnDef, 'name'>): string {
  const prop = obj.properties?.[col.name];
  const text = cellText(obj, col);
  return (instantOf(prop) === null ? text : `${text}\n${prop}`).toLowerCase();
}

/** The raw value sorting uses: the property when it is a number or a moment, else the cell text. */
function sortValue(obj: ObjectData, col: string): number | string {
  const prop = obj.properties?.[col];
  if (typeof prop === 'number') return prop;
  const at = instantOf(prop);
  if (at !== null) return at;
  const text = cellText(obj, { name: col });
  const n = parseSortableNumber(text);
  return n ?? text;
}

const SIZE_UNITS: Record<string, number> = { b: 1, kb: 1024, mb: 1024 ** 2, gb: 1024 ** 3, tb: 1024 ** 4 };

/** `12`, `-3.5`, `1,024`, `4.2 MB` as numbers; anything else null. */
export function parseSortableNumber(text: string): number | null {
  const t = text.trim();
  if (!t) return null;
  const m = /^(-?[\d,]*\.?\d+)\s*(b|kb|mb|gb|tb)?$/i.exec(t);
  if (!m) return null;
  const n = Number(m[1].replace(/,/g, ''));
  if (!Number.isFinite(n)) return null;
  return m[2] ? n * SIZE_UNITS[m[2].toLowerCase()] : n;
}


export function compareRows(a: ObjectData, b: ObjectData, col: string): number {
  const va = sortValue(a, col);
  const vb = sortValue(b, col);
  if (typeof va === 'number' && typeof vb === 'number') return va - vb;
  // Numbers before text, empty last.
  if (typeof va === 'number') return -1;
  if (typeof vb === 'number') return 1;
  if (va === '' && vb !== '') return 1;
  if (vb === '' && va !== '') return -1;
  return compareNames(va, vb);
}

interface ParsedFilter { column: string | null; text: string }

export function parseFilter(filter: string, columns: readonly ColumnDef[]): ParsedFilter {
  const raw = filter.trim();
  const m = /^([A-Za-z_][\w.]*)\s*[:=]\s*(.*)$/.exec(raw);
  if (m) {
    const name = columns.find(c => c.name.toLowerCase() === m[1].toLowerCase() || c.label.toLowerCase() === m[1].toLowerCase());
    if (name) return { column: name.name, text: m[2].toLowerCase() };
  }
  return { column: null, text: raw.toLowerCase() };
}

function rowMatches(obj: ObjectData, columns: readonly ColumnDef[], f: ParsedFilter): boolean {
  if (!f.text) return true;
  if (f.column) return searchText(obj, { name: f.column }).includes(f.text);
  if ((obj.displayName ?? '').toLowerCase().includes(f.text)) return true;
  return columns.some(c => searchText(obj, c).includes(f.text));
}

/** The rows the view shows, in the order it shows them (stable: ties keep the command's order). */
export function applyView(objects: readonly ObjectData[], columns: readonly ColumnDef[], view: GridView): ObjectData[] {
  const f = parseFilter(view.filter, columns);
  let rows = f.text ? objects.filter(o => rowMatches(o, columns, f)) : objects.slice();
  const sortBy = view.sortBy;
  if (sortBy) {
    const dir = view.sortDir === 'desc' ? -1 : 1;
    rows = rows
      .map((obj, i) => ({ obj, i }))
      .sort((a, b) => compareRows(a.obj, b.obj, sortBy) * dir || a.i - b.i)
      .map(x => x.obj);
  }
  return rows;
}

export interface RowGroup {
  key: string;
  rows: ObjectData[];
}

/** Rows grouped by a column's cell text, groups in first-seen order (after the view's sort). */
export function groupRows(rows: readonly ObjectData[], groupBy: string): RowGroup[] {
  const groups = new Map<string, ObjectData[]>();
  for (const row of rows) {
    const key = cellText(row, { name: groupBy });
    const list = groups.get(key);
    if (list) list.push(row);
    else groups.set(key, [row]);
  }
  return [...groups].map(([key, list]) => ({ key, rows: list }));
}

/** The next sort for a header click: ascending, then descending, then the command's own order. */
export function nextSort(view: GridView, column: string): Pick<GridView, 'sortBy' | 'sortDir'> {
  if (view.sortBy !== column) return { sortBy: column, sortDir: 'asc' };
  if (view.sortDir === 'asc') return { sortBy: column, sortDir: 'desc' };
  return { sortBy: null, sortDir: 'asc' };
}

/** The most rows the table groups (grouped rows are drawn without the row window). */
export const MAX_GROUPED_ROWS = 2000;
