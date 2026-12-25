/**
 * What needs the user, in one list: the Inbox's "Needs you", as items that can be opened, answered and stepped through
 * (`QuestionsPill`, `NoticeColumn`). An item stays until it is answered, dismissed or put away, and there is one of these
 * for every row of that list, so the status bar, the panel and the Inbox say the same number.
 *
 * This is what the WINDOW sees asking; which of it counts is its daemon's list (`needs-you-list.ts`).
 * Pure: the store (`questions.svelte.ts`) hands it what the Inbox, posts and surfaces stores hold. Nothing here decides
 * whether something needs the user: a post's daemon did (`needsYou`), and the Inbox lists it. This only finds what each row
 * is, and orders them oldest first (the one that has waited longest is the one to answer first).
 *
 *   - post: a post, drawn and answered as its card (an option question, a reply box, an interview round, a form);
 *   - surface: a panel waiting on an answer, on a host from before posts;
 *   - request: a credential or replace-the-server question the backend is asking (it has its dialog);
 *   - thread: what is dealt with where it is (a permission prompt, a terminal's own prompt, a host that is down).
 */
import type { Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { InboxEntry } from './inbox-items';
import type { PlanAttentionItem } from './project-plan';
import { withLocalTimes } from './time-link';

interface QuestionBase {
  key: string;
  since: number;
  title: string;
  asker: string | null;
  where: string | null;
  /** The project it belongs to (a post's window key), when known: the next question prefers the same one. */
  group: string | null;
}

export type QuestionItem =
  | (QuestionBase & { kind: 'post'; post: Post })
  | (QuestionBase & { kind: 'surface'; surface: Surface })
  | (QuestionBase & { kind: 'request' | 'thread'; entry: InboxEntry })
  /** One its daemon lists and the window holds nothing of: an outage, a prompt it does not show (needs-you-list.ts). */
  | (QuestionBase & { kind: 'listed'; item: PlanAttentionItem });

export interface QuestionSources {
  /** The Inbox's "Needs you". */
  needs: readonly InboxEntry[];
  posts: readonly Post[];
  surfaces: readonly Surface[];
  now: number;
}

function sinceOf(text: string | null | undefined, fallback: number): number {
  const t = text ? Date.parse(text) : NaN;
  return Number.isFinite(t) ? t : fallback;
}

function postTitle(p: Post): string {
  return p.title?.trim()
    || (p.body && withLocalTimes(p.body))?.replace(/\s+/g, ' ').trim().slice(0, 80)
    || 'Question';
}

export function questionsFrom(src: QuestionSources): QuestionItem[] {
  const postAt = (at: { windowKey: string; noticeId: string } | undefined) =>
    at && src.posts.find((p) => p.id === at.noticeId && p.windowKey === at.windowKey);

  const itemOf = (e: InboxEntry): QuestionItem => {
    const it = e.item;
    const post = it.kind === 'project-notice' ? postAt({ windowKey: it.windowKey, noticeId: it.noticeId }) : it.kind === 'surface' ? postAt(it.notice) : undefined;
    if (post) {
      return {
        kind: 'post',
        key: `post:${post.hostKey}:${post.id}`,
        since: sinceOf(post.updatedAt, src.now),
        title: postTitle(post),
        asker: post.from.name ?? post.from.agent ?? null,
        where: post.projectName || null,
        group: post.windowKey || null,
        post
      };
    }
    const surface = it.kind === 'surface' ? src.surfaces.find((s) => s.id === it.surfaceId && s.ownerProcessId === it.ownerProcessId) : undefined;
    if (surface) {
      return {
        kind: 'surface',
        key: `surface:${surface.ownerProcessId}:${surface.id}`,
        since: e.since ?? src.now,
        title: surface.title ?? 'Question',
        asker: surface.emitter?.name ?? null,
        where: null,
        group: null,
        surface
      };
    }
    return {
      kind: it.kind === 'request' ? 'request' : 'thread',
      key: e.key,
      since: e.since ?? src.now,
      title: e.title,
      asker: null,
      where: e.where.join(' · ') || null,
      group: null,
      entry: e
    };
  };

  return src.needs.map(itemOf).sort((a, b) => a.since - b.since || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));
}
