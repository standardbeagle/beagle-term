/**
 * WHERE a post may show — the one decision, made here from facts the daemon supplies (a post's owner,
 * `from.processId`; a surface's `review` mark, which the daemon sets when its emitter waits on it; whether
 * the host keeps posts at all). Pure, so every view asks the same question and gets the same answer.
 *
 * The rule: a post never renders among agent terminals. Not beside a tile, not over the layout, not in a
 * pane's strip. It lives in the post column (the desktop's notice column), the Inbox and the rail. A terminal
 * or dock card carries only a marker ("asks you something", with a count) that opens the column at that
 * terminal's post. A surface that asks nothing — a pinned note, progress, a widget, a plain table — is a
 * live display and keeps its own placement, whatever placement a question asked for (`panel`, `overlay`):
 * a question lands in the column, and the API that asked for the panel still works.
 *
 * One place is the exception, by the user's choice: the agent detail view (a pane whose terminal is an agent)
 * draws that agent's OWN posts in its top carousel, one card at a time, capped in height above the stretched
 * terminal (agent-carousel.ts, AgentCarousel.svelte) — never another agent's, and never inside the terminal's
 * area. The column, the Inbox and the rail still show them; answering in any of them clears all of them.
 *
 * A host whose daemon predates posts has no post to open, so its questions stay where they always were
 * (`legacy`): the window degrades to the old placement rather than losing the question.
 */
import type { Post } from '$lib/stores/posts.svelte';

/** What a surface is, for placement: the fields the daemon's facts are in. */
export interface PlacedSurface {
  ownerProcessId: string;
  id: string;
  kind: string;
  data: Record<string, unknown>;
  review?: { state: string } | null;
}

/** `display`: drawn where its emitter put it. `post`: only the column (a marker on its terminal). `legacy`: an old host's question, drawn as before. */
export type SurfaceRoute = 'display' | 'post' | 'legacy';

const INTERVIEW_APP = 'beagle-interview/1';

/** Whether a surface asks the user: an interview, or one its emitter waits on (the daemon's `review` mark). */
export function surfaceAsks(s: Pick<PlacedSurface, 'kind' | 'data' | 'review'>): boolean {
  return (s.kind === 'frame' && s.data?.app === INTERVIEW_APP) || !!s.review;
}

/** Where a surface goes. `hostKeepsPosts`: its daemon answered `post:list`. */
export function routeSurface(s: Pick<PlacedSurface, 'kind' | 'data' | 'review'>, hostKeepsPosts: boolean): SurfaceRoute {
  if (!surfaceAsks(s)) return 'display';
  return hostKeepsPosts ? 'post' : 'legacy';
}

/**
 * The post a surface is, on its host: the one in the surface's thread from its owner — the open one if a
 * round is waiting, else the latest (an interview between rounds still opens on its thread). Undefined when
 * the host has not posted it yet.
 */
export function postOfSurface(list: readonly Post[], hostKey: string, ownerProcessId: string, surfaceId: string): Post | undefined {
  const mine = list.filter((p) => p.hostKey === hostKey && p.from.processId === ownerProcessId && p.surface?.id === surfaceId);
  return mine.find((p) => p.state === 'open' && p.dismissedAt === null)
    ?? [...mine].sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0];
}

/**
 * What a terminal's marker counts: the posts it OWNS that still wait on the user, oldest first (the one the marker
 * opens). The daemon says which do (`waits`): one that was opened and closed again, or cleared from the Inbox, is still
 * counted until it is answered, dismissed or withdrawn; {@link anyNew} says whether the mark may move. Owners are the daemon process ids behind the terminal; another agent's posts never count,
 * whatever is beside it on screen.
 */
export function askingPostsOf(list: readonly Post[], owners: readonly (string | null | undefined)[]): Post[] {
  const ids = new Set(owners.filter((o): o is string => !!o));
  if (ids.size === 0) return [];
  return list
    .filter((p) => p.waits !== 'none' && !postFinished(p) && !!p.from.processId && ids.has(p.from.processId))
    .sort((a, b) => a.createdAt.localeCompare(b.createdAt));
}

/** Whether any of them was not seen yet: only then does a mark move or flash. */
export const anyNew = (list: readonly Post[]): boolean => list.some((p) => p.waits === 'new');

/** The words a marker says. */
export function markerText(count: number): string {
  return count === 1 ? 'Asks you something' : `Asks you ${count} things`;
}

/** Whether a post no longer asks anything: answered, closed, or an interview its agent finished. */
export function postFinished(p: Post): boolean {
  if (!p.answerable) return true;
  const data = p.surface?.data;
  return !!data && data.app === INTERVIEW_APP && data.status === 'done';
}

const postKey = (p: Pick<Post, 'hostKey' | 'id'>): string => `${p.hostKey}\u0000${p.id}`;

/**
 * The question that takes over a column showing a finished post: one that ARRIVED while it was shown
 * (not in `known`, the questions there were when the column last changed), oldest first, its own project
 * before another's. A finished interview left on screen while a new one waited only in the Inbox is what
 * this fixes; a column the user pointed at an old finished post is not yanked to a question that was
 * already waiting, and a column showing a live question is never switched.
 */
export function questionTakingOver(shown: Post | undefined, questions: readonly Post[], known: ReadonlySet<string>): Post | undefined {
  if (!shown || !postFinished(shown)) return undefined;
  const fresh = questions
    .filter((q) => q.answerable && !postFinished(q) && !known.has(postKey(q)) && postKey(q) !== postKey(shown))
    .sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  return fresh.find((q) => q.windowKey === shown.windowKey) ?? fresh[0];
}

/** The keys of `questions`, for `questionTakingOver`'s `known`. */
export function questionKeys(questions: readonly Post[]): Set<string> {
  return new Set(questions.map(postKey));
}
