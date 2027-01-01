/**
 * What stands above an agent's stretched terminal (AgentCarousel), and in what order: the notes its program pinned, newest first.
 *
 * What the agent posted for the user is in the window's one panel and only there (post-placement.ts); a panel its program opened is
 * its pane's tab (PaneTabs). So a page is on screen once. Pure: the component and its tests ask the same question.
 *
 * Ownership is the existing linkage: the owner ids the pane's surface strip and post marker already use (`surfaceOwnersOf` in
 * Terminal.svelte).
 */
import type { Surface } from '$lib/stores/surfaces.svelte';
import { routeSurface, type SurfaceRoute } from './post-placement';

export interface CarouselItem {
  key: string;
  at: number;
  surface: Surface;
}

const time = (iso: string | null | undefined): number => {
  const t = iso ? Date.parse(iso) : NaN;
  return Number.isFinite(t) ? t : 0;
};

const noteKey = (s: Pick<Surface, 'sessionManagerId' | 'ownerProcessId' | 'id'>): string =>
  `surface:${s.sessionManagerId}\u0000${s.ownerProcessId}\u0000${s.id}`;

/**
 * The cards for a terminal whose daemon process ids are `owners`, in display order.
 * `routeOf` says where a surface goes on this window (`surfaceRoute`); a test passes its own. `panels`: whatever placement it asked
 * for, for a chat, which has no pane whose tabs would show it.
 */
export function carouselItems(
  surfaces: readonly Surface[],
  owners: readonly (string | null | undefined)[],
  routeOf: (s: Surface) => SurfaceRoute = (s) => routeSurface(s, false),
  panels = false
): CarouselItem[] {
  const ids = new Set(owners.filter((o): o is string => !!o));
  const items = new Map<string, CarouselItem>();
  for (const s of surfaces) {
    if (!ids.has(s.ownerProcessId) || s.state === 'closed' || (!panels && s.placement !== 'pinned') || routeOf(s) !== 'display') continue;
    const key = noteKey(s);
    if (!items.has(key)) items.set(key, { key, at: time(s.updatedAt) || s.seq, surface: s });
  }
  return [...items.values()].sort((a, b) => b.at - a.at);
}

/**
 * Which card is current after the list changed. A card that arrived since the last look becomes current, unless the user is
 * working in the carousel right now (`interacting`: focus or the pointer is in it), when the card under them stays. A current
 * card that left gives way to the first. Never moves focus: it only names the card.
 */
export function nextCurrent(
  items: readonly CarouselItem[],
  current: string | null,
  known: ReadonlySet<string>,
  interacting: boolean
): string | null {
  if (items.length === 0) return null;
  if (!interacting && known.size > 0) {
    const arrived = items.find((i) => !known.has(i.key));
    if (arrived) return arrived.key;
  }
  if (current && items.some((i) => i.key === current)) return current;
  return items[0].key;
}

/** The index `delta` steps from `index` in a list of `length`, wrapping round. */
export function stepIndex(index: number, delta: number, length: number): number {
  if (length <= 0) return 0;
  return (((index + delta) % length) + length) % length;
}

/** The collapsed strip's words. */
export function carouselStripText(items: readonly CarouselItem[]): string {
  const noun = items.every((i) => i.surface.placement === 'pinned') ? 'pinned note' : 'card';
  return `${items.length} ${noun}${items.length === 1 ? '' : 's'}`;
}
