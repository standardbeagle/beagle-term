/**
 * A desktop's dock columns — how closely each docked terminal is watched.
 *
 * The daemon that owns the desktop holds them (`desktop.setDockColumns`, `DockColumns.cs`) and
 * every window draws the same ones; a process's placement names its column. These are the shapes
 * and the few rules a window needs to read what the daemon sent, and to build the next list it
 * asks the daemon for. The daemon validates and decides (a removed column's terminals go to the
 * first); nothing here re-decides it — a read only has to know where an unnamed column lands.
 *
 * - `preview`: each terminal as a live miniature of its screen, the same for every program.
 * - `compact`: each terminal as a small icon with badges.
 */

export type DockColumnType = 'preview' | 'compact';

export interface DockColumn {
  id: string;
  type: DockColumnType;
}

export const DOCK_COLUMN_TYPES: readonly DockColumnType[] = ['preview', 'compact'];

/** Mirrors `DockColumns.MaxColumns` (the daemon refuses more). */
export const MAX_DOCK_COLUMNS = 6;

export const DEFAULT_DOCK_COLUMN_ID = 'main';

/** What a desktop that never set columns has, and what a daemon that predates columns means. */
export const DEFAULT_DOCK_COLUMNS: readonly DockColumn[] = Object.freeze([
  Object.freeze({ id: DEFAULT_DOCK_COLUMN_ID, type: 'preview' as const })
]);

export const DOCK_COLUMN_LABEL: Record<DockColumnType, string> = {
  preview: 'Preview',
  compact: 'Compact'
};

export function isDockColumnType(t: unknown): t is DockColumnType {
  return t === 'preview' || t === 'compact';
}

/**
 * The columns a wire row carries, or null when it carries none (an older daemon, or a row that did
 * not include them). Entries that are not columns are dropped; an empty result is null.
 */
export function parseDockColumns(raw: unknown): DockColumn[] | null {
  if (!Array.isArray(raw)) return null;
  const out: DockColumn[] = [];
  const seen = new Set<string>();
  for (const c of raw) {
    if (!c || typeof c !== 'object') continue;
    const { id, type } = c as { id?: unknown; type?: unknown };
    if (typeof id !== 'string' || id === '' || seen.has(id) || !isDockColumnType(type)) continue;
    seen.add(id);
    out.push({ id, type });
  }
  return out.length > 0 ? out : null;
}

/** The column a placement's `column` resolves to: itself when listed, else the first. */
export function resolveColumnId(columns: readonly DockColumn[], columnId: string | null | undefined): string {
  const all = columns.length > 0 ? columns : DEFAULT_DOCK_COLUMNS;
  return all.find((c) => c.id === columnId)?.id ?? all[0].id;
}

/**
 * The column a CLI or agent names (`ui dock move`): an id, else a 1-based position, else a type
 * (the first column of it). Mirrors `DockColumns.Find`, the rule `desktop.setPlacement` applies.
 */
export function findColumn(columns: readonly DockColumn[], ref: string | null | undefined): DockColumn | null {
  if (!ref) return null;
  const all = columns.length > 0 ? columns : DEFAULT_DOCK_COLUMNS;
  const byId = all.find((c) => c.id === ref);
  if (byId) return byId;
  if (/^[0-9]+$/.test(ref)) {
    const n = Number(ref);
    return n >= 1 && n <= all.length ? all[n - 1] : null;
  }
  return all.find((c) => c.type === ref.toLowerCase()) ?? null;
}

/**
 * What this window shows of a dock, over the columns its desktop has:
 *
 * - `both` — every column as the desktop arranged it;
 * - `icons` / `minis` — every docked terminal in ONE column of that kind, whatever column it sits in.
 *
 * A view only draws: no terminal's column changes, so `both` puts each back where it was. A column the user closed with
 * its × is `hidden`: not drawn at all, and what is in it is counted. Choosing a view shows everything again, so "Icons
 * only" never leaves a terminal out.
 */
export type DockView = 'both' | 'icons' | 'minis';
export const DOCK_VIEWS: readonly DockView[] = ['both', 'minis', 'icons'];
export const DOCK_VIEW_LABEL: Record<DockView, string> = { both: 'Minis and icons', minis: 'Minis only', icons: 'Icons only' };
export const isDockView = (v: unknown): v is DockView => v === 'both' || v === 'icons' || v === 'minis';

/** A column as drawn, and the desktop's columns whose terminals it draws. */
export interface DrawnColumn {
  column: DockColumn;
  from: readonly string[];
}

const VIEW_PREFIX = 'view:';
/** Whether a drawn column is a view's, not one of the desktop's: it can be hidden and sized, never edited or moved. */
export const isViewColumn = (columnId: string): boolean => columnId.startsWith(VIEW_PREFIX);

/** The columns drawn, in order. `hidden` are the drawn columns' ids the user closed. */
export function drawnColumns(columns: readonly DockColumn[], view: DockView, hidden: readonly string[]): DrawnColumn[] {
  const all = columns.length > 0 ? columns : DEFAULT_DOCK_COLUMNS;
  const drawn: DrawnColumn[] = view === 'both'
    ? all.map((column) => ({ column, from: [column.id] }))
    : [{ column: { id: VIEW_PREFIX + view, type: view === 'icons' ? 'compact' : 'preview' }, from: all.map((c) => c.id) }];
  return drawn.filter((d) => !hidden.includes(d.column.id));
}

/** A fresh column id, unique among `columns`. Short and path-safe, as the daemon requires. */
export function newColumnId(columns: readonly DockColumn[], random: () => string = () => Math.random().toString(36).slice(2, 8)): string {
  for (;;) {
    const id = `c-${random()}`;
    if (!columns.some((c) => c.id === id)) return id;
  }
}

/** The list with a column of `type` added at the end, or null when the dock is full. */
export function withColumnAdded(columns: readonly DockColumn[], type: DockColumnType, id = newColumnId(columns)): DockColumn[] | null {
  if (columns.length >= MAX_DOCK_COLUMNS) return null;
  return [...columns, { id, type }];
}

/** The list without `columnId`, or null when it is the last column (a dock keeps one). */
export function withColumnRemoved(columns: readonly DockColumn[], columnId: string): DockColumn[] | null {
  if (columns.length <= 1 || !columns.some((c) => c.id === columnId)) return null;
  return columns.filter((c) => c.id !== columnId);
}

/** The list with `columnId` turned into `type`, or null when nothing changes. */
export function withColumnType(columns: readonly DockColumn[], columnId: string, type: DockColumnType): DockColumn[] | null {
  const at = columns.findIndex((c) => c.id === columnId);
  if (at < 0 || columns[at].type === type) return null;
  return columns.map((c, i) => (i === at ? { ...c, type } : c));
}

/** The list with `columnId` moved by `delta` places, or null when it cannot move. */
export function withColumnMoved(columns: readonly DockColumn[], columnId: string, delta: number): DockColumn[] | null {
  const at = columns.findIndex((c) => c.id === columnId);
  const to = at + delta;
  if (at < 0 || to < 0 || to >= columns.length || to === at) return null;
  const next = [...columns];
  const [moved] = next.splice(at, 1);
  next.splice(to, 0, moved);
  return next;
}

export function sameColumns(a: readonly DockColumn[], b: readonly DockColumn[]): boolean {
  return a.length === b.length && a.every((c, i) => c.id === b[i].id && c.type === b[i].type);
}

/** How wide each column type is drawn by default, and the range a drag may resize it to (px). */
export const DOCK_COLUMN_WIDTH: Record<DockColumnType, { default: number; min: number; max: number }> = {
  preview: { default: 340, min: 200, max: 760 },
  compact: { default: 100, min: 76, max: 180 }
};

/** A collapsed column is a strip of its terminals' rings. */
export const DOCK_COLUMN_COLLAPSED_WIDTH = 40;

export function clampColumnWidth(type: DockColumnType, width: number): number {
  const w = DOCK_COLUMN_WIDTH[type];
  return Math.min(w.max, Math.max(w.min, Math.round(width)));
}
