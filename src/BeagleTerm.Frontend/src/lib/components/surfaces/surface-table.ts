/**
 * Rows of a `table` surface (docs/features/surfaces.md), read into one shape for SurfaceCard.
 *
 * Two spellings reach the window. An ordinary `surface.post` table sends each row as a plain record of
 * cells. A published widget (`surface.publish`, `beaglectl widget publish`) always sends the typed form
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
    out.push({ key, id, status, cells: r.cells });
  }
  return out;
}
