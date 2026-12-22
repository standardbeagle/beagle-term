/**
 * Where the dock draws background work: in the docked terminals' own columns, minis with the minis and icons with the icons.
 *
 * With `both` drawn, an item goes to the first drawn column of its kind. The desktop has none of that kind: a column for
 * them is drawn while there is something in it (never stored: the desktop's columns are the daemon's, and shared). It has
 * one and the user closed it: the item is hidden with it, and counted. A view of one kind draws everything in its one column.
 */
import type { WorkView } from './work-items';
import type { DockColumn, DockColumnType, DockView, DrawnColumn } from './dock-columns';

export const WORK_COLUMN: Record<WorkView, string> = { mini: 'view:work-minis', icon: 'view:work-icons' };
const TYPE: Record<WorkView, DockColumnType> = { mini: 'preview', icon: 'compact' };
export const isWorkColumn = (columnId: string): boolean => columnId === WORK_COLUMN.mini || columnId === WORK_COLUMN.icon;

export interface WorkColumns {
  /** The columns drawn, those made for background work included: minis first, icons last. */
  drawn: DrawnColumn[];
  /** The drawn column of each kind of item; null where the user closed it. */
  at: Record<WorkView, string | null>;
}

/** `held` is the kinds of item there are to draw. */
export function placeWork(drawn: readonly DrawnColumn[], columns: readonly DockColumn[], view: DockView,
  isHidden: (columnId: string) => boolean, held: ReadonlySet<WorkView>): WorkColumns {
  if (view !== 'both') {
    const one = drawn[0]?.column.id ?? null;
    return { drawn: [...drawn], at: { mini: one, icon: one } };
  }
  const made: Record<WorkView, DrawnColumn[]> = { mini: [], icon: [] };
  const place = (v: WorkView): string | null => {
    const own = drawn.find((d) => d.column.type === TYPE[v]);
    if (own) return own.column.id;
    if (columns.some((c) => c.type === TYPE[v]) || isHidden(WORK_COLUMN[v])) return null;
    if (held.has(v)) made[v] = [{ column: { id: WORK_COLUMN[v], type: TYPE[v] }, from: [] }];
    return WORK_COLUMN[v];
  };
  const at = { mini: place('mini'), icon: place('icon') };
  return { drawn: [...made.mini, ...drawn, ...made.icon], at };
}
