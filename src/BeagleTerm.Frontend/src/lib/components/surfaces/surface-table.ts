/**
 * Rows of a `table` surface (docs/features/surfaces.md), read into one shape for SurfaceCard.
 *
 * Two spellings reach the window. An ordinary `surface.post` table sends each row as a plain record of
 * cells. A published widget (`surface.publish`, `bctl widget publish`) always sends the typed form
 * the daemon rebuilt: `{id?, status?, cells}`. Pure, so it is tested without a DOM.
 */

export const ROW_STATUSES = ['ok', 'info', 'warn', 'error', 'muted'] as const;
export type RowStatus = (typeof ROW_STATUSES)[number];

/** Rows the window draws at most, as the daemon caps a published table. */
export const MAX_TABLE_ROWS = 500;

export interface TableRow {
  /** What the row is keyed by when drawn: its own id when it has a unique one, else its position. */
  key: string;
  id?: string;
  status?: RowStatus;
  cells: Record<string, unknown>;
  /** What a column sorts by where its cell is formatted text (`1.2 MB`), by column key. */
  sort?: Record<string, number>;
}

function isRecord(v: unknown): v is Record<string, unknown> {
  return !!v && typeof v === 'object' && !Array.isArray(v);
}

export function readRows(raw: unknown): TableRow[] {
  if (!Array.isArray(raw)) return [];
  const seen = new Set<string>();
  const out: TableRow[] = [];
  for (const [i, r] of raw.slice(0, MAX_TABLE_ROWS).entries()) {
    if (!isRecord(r)) continue;
    if (!isRecord(r.cells)) {
      out.push({ key: `#${i}`, cells: r });
      continue;
    }
    const id = typeof r.id === 'string' || typeof r.id === 'number' ? String(r.id) : undefined;
    const status = typeof r.status === 'string' && (ROW_STATUSES as readonly string[]).includes(r.status)
      ? (r.status as RowStatus) : undefined;
    // A repeated id would break a keyed list; the daemon refuses one, an ordinary table may not.
    const key = id !== undefined && !seen.has(id) ? `id:${id}` : `#${i}`;
    if (id !== undefined) seen.add(id);
    out.push({ key, id, status, cells: r.cells, ...(isRecord(r.sort) ? { sort: r.sort as Record<string, number> } : {}) });
  }
  return out;
}

export interface TableSort {
  column: string;
  descending: boolean;
}

/** The sort after a press on a column's heading: up, then down, then the order the rows came in. */
export function nextSort(now: TableSort | null, column: string): TableSort | null {
  if (now?.column !== column) return { column, descending: false };
  return now.descending ? null : { column, descending: true };
}

const text = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

function sortValue(row: TableRow, column: string): number | string | null {
  const given = row.sort?.[column];
  if (typeof given === 'number') return given;
  const cell = row.cells[column];
  if (typeof cell === 'number') return cell;
  return cell === null || cell === undefined || cell === '' ? null : typeof cell === 'object' ? JSON.stringify(cell) : String(cell);
}

/** The rows by one column: numbers before text, an empty cell always last, equal ones in the order they came. */
export function sortRows(rows: readonly TableRow[], sort: TableSort | null): TableRow[] {
  if (!sort) return [...rows];
  const sign = sort.descending ? -1 : 1;
  return rows
    .map((row) => ({ row, value: sortValue(row, sort.column) }))
    .sort((a, b) => {
      if (a.value === null || b.value === null) return (a.value === null ? 1 : 0) - (b.value === null ? 1 : 0);
      if (typeof a.value === 'number' && typeof b.value === 'number') return sign * (a.value - b.value);
      if (typeof a.value !== typeof b.value) return sign * (typeof a.value === 'number' ? -1 : 1);
      return sign * text.compare(String(a.value), String(b.value));
    })
    .map((x) => x.row);
}
