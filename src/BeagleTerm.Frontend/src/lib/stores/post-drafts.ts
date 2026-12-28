/**
 * What the user has written into a question's card, kept outside the component: Esc, the × and a desktop switch all
 * destroy the card, and a half-filled answer must come back as it was left. (An interview's is `interview-state`.)
 * Read once when a card starts on a question and written as the user types, so nothing here is reactive.
 *
 * It is one window's draft and nobody else's: held in memory only, and only for the most recent few.
 */
import type { Draft } from '$lib/components/surfaces/interview/interview-model';
import type { PostRound, QuestionDraft } from '$lib/utils/post-round';
import type { Post } from './post-model';

/** A window open for days meets many questions. */
export const MAX_POST_DRAFTS = 32;

export interface PostDrafts<T> {
  get(key: string): T | undefined;
  /** Keeps a draft; past `MAX_POST_DRAFTS` the one written longest ago goes. */
  keep(key: string, draft: T): void;
  forget(key: string): void;
  reset(): void;
}

export function createPostDrafts<T>(): PostDrafts<T> {
  const held = new Map<string, T>();
  return {
    get: (key) => held.get(key),
    keep(key, draft) {
      held.delete(key);
      held.set(key, draft);
      for (const oldest of held.keys()) {
        if (held.size <= MAX_POST_DRAFTS) break;
        held.delete(oldest);
      }
    },
    forget: (key) => void held.delete(key),
    reset: () => held.clear()
  };
}

/** What a draft belongs to: a question posted again under the same id is a new one, and starts clean. */
export const draftKeyOf = (p: Pick<Post, 'hostKey' | 'id' | 'postedAt'>): string => `${p.hostKey}\u0000${p.id}\u0000${p.postedAt}`;

/** A single question: what is chosen, and the words beside it. */
export const cardDrafts = createPostDrafts<{ draft: Draft; text: string }>();
/** A program's round: its answers, the round they were written for, and how that read then. */
export const roundDrafts = createPostDrafts<{ drafts: Record<string, QuestionDraft>; round: PostRound; fingerprint: string }>();

export function resetPostDrafts(): void {
  cardDrafts.reset();
  roundDrafts.reset();
}
