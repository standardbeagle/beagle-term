/**
 * The rail's key routing (spec v11 §5.1), kept pure so the three rules are tested without a page.
 *
 * window-keys.ts's `globalKeyDown` is a window CAPTURE listener, so it sees every key before the
 * rail's own handler. It asks {@link routeRailKey} first:
 *
 *   - Rule 1: on a rail row, a key the `rail` map knows is the rail's — the global map is not
 *     consulted, so Ctrl+W on a child row can never close "the active desktop".
 *   - Rule 2: in a text field inside the rail (rename, later the filter) the rail map is not
 *     consulted at all and editing stays native. The global keys that mean something to a text
 *     field are left to it (Ctrl+arrows move by word) or swallowed (Ctrl+W does nothing).
 */

/** The attribute that marks a rail tree; set on each `role=tree` the rail renders. */
export const RAIL_KEYS_ATTR = 'data-rail-keys';

export type RailKeyRoute =
  /** Not the rail's: the global map handles it as before. */
  | 'global'
  /** The rail's own handler will act; the global listener must leave the event alone. */
  | 'rail'
  /** A text field's native editing; nobody handles it. */
  | 'native'
  /** Consumed and ignored: prevent the default, act on nothing. */
  | 'swallow';

/** An element that takes typed text, where editing keys must stay native. */
export function isTextEntry(el: Element | null | undefined): boolean {
  if (!el) return false;
  const tag = el.tagName;
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return true;
  return (el as HTMLElement).isContentEditable === true;
}

/** In the sidebar at all, its lists that take no routed keys (Inbox, Backlog, Projects) included. */
export function inSidebar(el: Element | null | undefined): boolean {
  return !!el?.closest?.('nav.sidebar');
}

/** True when `el` is inside one of the rail's trees. */
export function inRail(el: Element | null | undefined): boolean {
  return !!el?.closest?.(`[${RAIL_KEYS_ATTR}]`);
}

/**
 * Decides who handles a key. `railAction` / `globalAction` are what the two maps would do with
 * the event (null when unbound), so this stays independent of the keymap's contents.
 */
export function routeRailKey(
  target: Element | null,
  event: { isComposing?: boolean },
  railAction: string | null,
  globalAction: string | null
): RailKeyRoute {
  if (!inRail(target)) return 'global';
  if (event.isComposing || isTextEntry(target)) {
    if (globalAction === 'desktop:close') return 'swallow';
    if (globalAction === 'desktop:prev' || globalAction === 'desktop:next') return 'native';
    return 'global';
  }
  return railAction ? 'rail' : 'global';
}

/**
 * Where focus goes when the focused row disappears. A desktop: the next desktop that survived,
 * else the previous one. A child: the next sibling that survived, else the previous sibling,
 * else its desktop — never out of its desktop while the desktop is still there.
 * `isTop(key)` says which keys are desktop rows.
 */
export function recoverFocus(
  prevKeys: readonly string[],
  nextKeys: readonly string[],
  lost: string,
  isTop: (key: string) => boolean
): string | null {
  const alive = new Set(nextKeys);
  const at = prevKeys.indexOf(lost);
  if (at < 0) return nextKeys[0] ?? null;
  const top = isTop(lost);
  for (let i = at + 1; i < prevKeys.length; i++) {
    const k = prevKeys[i];
    if (!top && isTop(k)) break;
    if (alive.has(k) && (!top || isTop(k))) return k;
  }
  for (let i = at - 1; i >= 0; i--) {
    const k = prevKeys[i];
    if (alive.has(k) && (!top || isTop(k))) return k;
  }
  return nextKeys[0] ?? null;
}
