/**
 * What the agent detail view's top carousel holds, and in what order — pure, so the component, its tests and
 * any other view of an agent ask the same question and get the same answer.
 *
 * The carousel shows what an agent posted for the user, one card at a time, above its stretched terminal:
 *
 * - its posts (`from.processId` is one of the terminal's daemon process ids) that are still for the user — a
 *   question it can still take an answer to, or an update / finished report nobody has read, resolved or
 *   dismissed yet. The daemon decides those facts (`answerable`, `readAt`, `resolved`, `dismissedAt`), so an
 *   answer given anywhere (another window, the phone, the post column) takes the card out here too
 *   (docs/design/shared-attention.md);
 * - its live displays (pinned notes — surfaces whose `ownerProcessId` is one of those ids) that do not ask
 *   anything: a surface that asks is a post, and is shown as one. Its panels are its pane's tabs (PaneTabs):
 *   AgentCarousel leaves them out before it asks here.
 *
 * Ownership is the existing linkage, nothing new: the same owner ids the pane's surface strip and post marker
 * already use (`surfaceOwnersOf` in Terminal.svelte).
 *
 * Order: whatever needs the user (a question, a blocked / decide notice, a review the emitter waits on) first;
 * otherwise newest first. Within "needs you", the oldest question first — it has waited longest.
 */
import type { Post } from '$lib/stores/post-model';
import { postSection } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import { routeSurface, type SurfaceRoute } from './post-placement';

export type CarouselItem =
  | { kind: 'post'; key: string; needsYou: boolean; at: number; post: Post }
  | { kind: 'surface'; key: string; needsYou: boolean; at: number; surface: Surface };

const INTERVIEW_APP = 'beagle-interview/1';

const time = (iso: string | null | undefined): number => {
  const t = iso ? Date.parse(iso) : NaN;
  return Number.isFinite(t) ? t : 0;
};

export const postItemKey = (p: Pick<Post, 'hostKey' | 'id'>): string => `post:${p.hostKey}\u0000${p.id}`;
export const surfaceItemKey = (s: Pick<Surface, 'sessionManagerId' | 'ownerProcessId' | 'id'>): string =>
  `surface:${s.sessionManagerId}\u0000${s.ownerProcessId}\u0000${s.id}`;

/** Whether a post is still for the user here: it takes an answer, or it is news nobody has acted on. */
export function postForCarousel(p: Post): boolean {
  if (p.dismissedAt !== null || p.state !== 'open') return false;
  if (p.answerable) return true;
  // Asked once and no longer answerable (answered, its poster gone): its record is the archive's, not ours.
  if (p.question !== null || p.surface !== null || p.round !== null || p.replyable) return false;
  return p.readAt === null && p.resolved === null;
}

/** Whether a post waits on the user: a question, or a notice that says it needs them. */
export function postNeedsYou(p: Post): boolean {
  return p.answerable || postSection(p) === 'needs';
}

/** Whether a post is an interview (drawn by its popup, never inline). */
export function postIsInterview(p: Post): boolean {
  return p.surface?.kind === 'frame' && p.surface.data?.app === INTERVIEW_APP;
}

/**
 * The carousel's cards for a terminal whose daemon process ids are `owners`, in display order.
 * `routeOf` says where a surface goes on this window (`surfaceRoute`); a test passes its own.
 */
export function carouselItems(
  posts: readonly Post[],
  surfaces: readonly Surface[],
  owners: readonly (string | null | undefined)[],
  routeOf: (s: Surface) => SurfaceRoute = (s) => routeSurface(s, false)
): CarouselItem[] {
  const ids = new Set(owners.filter((o): o is string => !!o));
  if (ids.size === 0) return [];
  const items: CarouselItem[] = [];
  const seen = new Set<string>();
  for (const p of posts) {
    if (!p.from.processId || !ids.has(p.from.processId) || !postForCarousel(p)) continue;
    const key = postItemKey(p);
    if (seen.has(key)) continue;
    seen.add(key);
    items.push({ kind: 'post', key, needsYou: postNeedsYou(p), at: time(p.updatedAt) || time(p.createdAt), post: p });
  }
  for (const s of surfaces) {
    if (!ids.has(s.ownerProcessId) || s.state === 'closed') continue;
    if (s.placement !== 'pinned' && s.placement !== 'panel') continue;
    if (s.review?.state === 'submitted') continue;
    const route = routeOf(s);
    // A surface that asks is a post on a host that keeps posts: shown once, as the post.
    if (route === 'post') continue;
    // An interview is answered in its popup (its chip is drawn by the carousel's bar, not as a card).
    if (s.kind === 'frame' && s.data?.app === INTERVIEW_APP) continue;
    const key = surfaceItemKey(s);
    if (seen.has(key)) continue;
    seen.add(key);
    items.push({
      kind: 'surface', key, needsYou: route === 'legacy' || s.review?.state === 'pending',
      at: time(s.updatedAt) || s.seq, surface: s
    });
  }
  return items.sort((a, b) => {
    if (a.needsYou !== b.needsYou) return a.needsYou ? -1 : 1;
    // Waiting on the user: the one that has waited longest first. Otherwise the newest first.
    return a.needsYou ? a.at - b.at : b.at - a.at;
  });
}

/**
 * Which card is current after the list changed. A card that arrived since the last look becomes current —
 * the newest arrival, needs-you before news — unless the user is working in the carousel right now
 * (`interacting`: focus or the pointer is in it), when the card under them stays. A current card that left
 * gives way to the one now at its position. Never moves focus: it only names the card.
 */
export function nextCurrent(
  items: readonly CarouselItem[],
  current: string | null,
  known: ReadonlySet<string>,
  interacting: boolean
): string | null {
  if (items.length === 0) return null;
  if (!interacting) {
    const arrived = items.filter((i) => !known.has(i.key));
    if (arrived.length > 0 && known.size > 0) {
      const needs = arrived.filter((i) => i.needsYou);
      const pick = (needs.length ? needs : arrived).reduce((a, b) => (b.at > a.at ? b : a));
      return pick.key;
    }
  }
  if (current && items.some((i) => i.key === current)) return current;
  return items[0].key;
}

/** The index `delta` steps from `index` in a list of `length`, wrapping round. */
export function stepIndex(index: number, delta: number, length: number): number {
  if (length <= 0) return 0;
  return (((index + delta) % length) + length) % length;
}

/** "3 notices" / "1 notice", and how many of them ask: the collapsed strip's words. */
export function carouselStripText(items: readonly CarouselItem[]): string {
  const n = items.length;
  const asking = items.filter((i) => i.needsYou).length;
  const base = `${n} ${n === 1 ? 'notice' : 'notices'}`;
  return asking > 0 ? `${base} · ${asking} ${asking === 1 ? 'needs' : 'need'} you` : base;
}
