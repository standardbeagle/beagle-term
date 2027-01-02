/**
 * Which of the rail's tabs are shown, and in what order. Pure: DesktopSidebar holds the one list of tabs,
 * rail-tabs.svelte.ts the saved arrangement, and that asks here.
 *
 * What is saved is only what the user did: the order, and the tabs put under More. Ids it does not know are kept
 * as they are, because a tab can go (or come back) with a release: hiding only Backlog must never hide the tab that
 * took its place, and a new tab is shown beside the one it stands after in the app's own order.
 */

export interface RailArrangement {
  /** Tab ids, first to last. Empty: the app's own order. */
  order: string[];
  /** Tab ids the user put under More. */
  hidden: string[];
}

export const RAIL_PREF_TABS = 'rail.tabs';

/** The desktops are the rail itself (collapsed, it shows nothing else), so their tab cannot be hidden. */
export const RAIL_HOME_TAB = 'sessions';

/** The app's own arrangement. A function: nobody can change it for the next caller. */
export const noArrangement = (): RailArrangement => ({ order: [], hidden: [] });

function ids(value: unknown): string[] {
  return Array.isArray(value) ? [...new Set(value.filter((v): v is string => typeof v === 'string' && v !== ''))] : [];
}

/** The saved text, or the app's own arrangement when there is none or it cannot be read. */
export function parseArrangement(raw: string | null | undefined): RailArrangement {
  if (!raw) return noArrangement();
  try {
    const v = JSON.parse(raw) as { order?: unknown; hidden?: unknown } | null;
    return { order: ids(v?.order), hidden: ids(v?.hidden).filter((id) => id !== RAIL_HOME_TAB) };
  } catch {
    return noArrangement();
  }
}

/** Every id, saved and known: the saved order, with each tab it lacks right after the one before it in the app's order. */
function fullOrder(known: readonly string[], order: readonly string[]): string[] {
  if (order.length === 0) return [...known];
  const out = [...order];
  known.forEach((id, i) => {
    if (out.includes(id)) return;
    const before = known.slice(0, i).reverse().find((k) => out.includes(k));
    out.splice(before === undefined ? 0 : out.indexOf(before) + 1, 0, id);
  });
  return out;
}

/** The known tabs in the user's order. */
export function orderTabs<T extends { id: string }>(tabs: readonly T[], arr: RailArrangement): T[] {
  return fullOrder(tabs.map((t) => t.id), arr.order).flatMap((id) => tabs.find((t) => t.id === id) ?? []);
}

/**
 * The tabs in the rail and the ones under More, together always all of them. A hidden tab is in the rail while it is
 * the open one (a tab list needs its selected tab) and while something in it needs the user.
 */
export function arrangeRail<T extends { id: string }>(
  tabs: readonly T[], arr: RailArrangement, now: { selected: string; needsUser: (tab: T) => boolean }
): { shown: T[]; more: T[] } {
  const shown: T[] = [];
  const more: T[] = [];
  for (const t of orderTabs(tabs, arr)) {
    const away = t.id !== RAIL_HOME_TAB && arr.hidden.includes(t.id) && t.id !== now.selected && !now.needsUser(t);
    (away ? more : shown).push(t);
  }
  return { shown, more };
}

export function setTabHidden(arr: RailArrangement, id: string, hidden: boolean): RailArrangement {
  const rest = arr.hidden.filter((h) => h !== id);
  return { order: arr.order, hidden: hidden && id !== RAIL_HOME_TAB ? [...rest, id] : rest };
}

/** The app's own arrangement for every tab there is; what the user put away of a tab that is gone waits for its return. */
export function resetArrangement(known: readonly string[], arr: RailArrangement): RailArrangement {
  return { order: [], hidden: arr.hidden.filter((id) => !known.includes(id)) };
}

/** `id` trades places with its neighbour among `among` (the tabs the user sees where they moved it); at an end, nothing. */
export function moveTab(known: readonly string[], arr: RailArrangement, id: string, step: 1 | -1, among: readonly string[]): RailArrangement {
  const order = fullOrder(known, arr.order);
  const seen = order.filter((o) => among.includes(o));
  const at = seen.indexOf(id);
  const other = at < 0 ? undefined : seen[at + step];
  if (other === undefined) return arr;
  return { order: order.map((o) => (o === id ? other : o === other ? id : o)), hidden: arr.hidden };
}
