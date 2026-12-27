/**
 * The files the user attaches to the answer to a question (docs/design/file-transfer.md, section 5), for the window and the phone:
 * each has one `createQuestionFiles` over its own wire, and one place every answer goes through (`send`).
 *
 * Held outside the components, like the words written into a card (`post-drafts.ts`): closing the card or switching the desktop
 * keeps them, and an upload goes on. An answer carries upload ids; the session server that holds the question makes files of them.
 */
import { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
import type { Post } from '$lib/stores/post-model';
import type { TryRequest } from './host-file-transfer';

const INTERVIEW_APP = 'beagle-interview/1';

/** A question files can be attached to. */
export interface FileQuestion {
  hostKey: string;
  /** What the uploads are for, as the session server names it (`AnswerFiles.PostKey`, `SurfaceKey`). */
  for: string;
  /** The route it was last seen by, for a host that has no other. */
  sessionManagerId: string;
  /** A question posted again under its id is another one. */
  posted?: string;
}

/** One file of an answer. `question`: the one it is on, in a round of several. */
export interface FileReference { uploadId: string; question?: string }

export interface Given { refused: string | null; settled?: boolean }

/** The round an answer to this page names, which is another question than the round before. */
const roundOf = (data: Record<string, unknown> | null | undefined): string =>
  data?.app === INTERVIEW_APP ? String(typeof data.round === 'number' ? data.round : 0) : '';

/** A page's own question. The post it is shown as has the same, so a file stays on it wherever it is drawn. */
export const surfaceQuestion = (
  s: { ownerProcessId: string; id: string; data: Record<string, unknown> | null; sessionManagerId: string }, hostKey: string
): FileQuestion => ({ hostKey, for: `surface:${s.ownerProcessId}/${s.id}#${roundOf(s.data)}`, sessionManagerId: s.sessionManagerId });

export function postQuestion(p: Post): FileQuestion {
  if (p.surface && p.from.processId) {
    return surfaceQuestion({ ownerProcessId: p.from.processId, id: p.surface.id, data: p.surface.data, sessionManagerId: p.sessionManagerId }, p.hostKey);
  }
  return { hostKey: p.hostKey, for: `post:${p.id}`, sessionManagerId: p.sessionManagerId, posted: p.postedAt };
}

/** Which of a program's questions the files go with: the protocol knows text only, so it is one that takes some. */
export const fileQuestionOf = (p: Post): string | null =>
  p.round?.protocol === 'question' ? (p.round.questions.find((q) => q.freeText || q.kind === 'text')?.id ?? null) : null;

/** Whether an answer to this post can carry files: it asks for a choice, words, or one of its page's buttons. */
export const takesFiles = (p: Post): boolean =>
  p.answerable && (p.round ? fileQuestionOf(p) !== null
    : p.question !== null || p.replyable || (p.surface?.actions ?? []).some((a) => a.effect.type === 'event'));

export const SENDING = 'Your answer is still on its way. Try again in a moment.';

/**
 * @param routeTo The way to a question's host now, as a request's fields.
 * @param hold Called while there are files on a question, which a reload of the page would lose; what it returns ends that.
 */
export function createQuestionFiles(tryRequest: TryRequest, routeTo: (q: FileQuestion) => Record<string, unknown>, hold?: () => () => void) {
  const held = new Map<string, { files: ChatAttachments; sending: boolean }>();
  const keyOf = (q: FileQuestion) => [q.hostKey, q.for, q.posted ?? ''].join('\u0000');

  return {
    /** The files on a question. Made when first asked for, and the same ones from then on. */
    of(q: FileQuestion): ChatAttachments {
      const key = keyOf(q);
      let entry = held.get(key);
      if (!entry) {
        let release: (() => void) | null = null;
        const files = new ChatAttachments(tryRequest, {
          for: q.for,
          route: () => routeTo(q),
          held(some) {
            if (some) return void (release ??= hold?.() ?? null);
            release?.();
            release = null;
          }
        });
        held.set(key, (entry = { files, sending: false }));
      }
      return entry.files;
    },
    /**
     * Gives an answer with the files on its question. Nothing goes while one of them is not complete, and they stay on the question
     * until the answer was taken.
     */
    async send(q: FileQuestion, give: (uploads: string[]) => Promise<Given>): Promise<Given> {
      const entry = held.get(keyOf(q));
      if (!entry?.files.items.length) return give([]);
      if (entry.sending) return { refused: SENDING };
      if (entry.files.blocked) return { refused: entry.files.blocked };
      const uploads = entry.files.uploads();
      entry.sending = true;
      try {
        const done = await give(uploads);
        if (done.settled) entry.files.clear();
        else if (!done.refused) entry.files.given(uploads);
        return done;
      } finally {
        entry.sending = false;
      }
    },
    /** The question is over: what was attached to it is given up. Not under an answer that is on its way, which decides that itself. */
    over(q: FileQuestion): void {
      const key = keyOf(q);
      const entry = held.get(key);
      if (!entry || entry.sending) return;
      // Kept in the map: a card that is still up holds these same files.
      if (entry.files.items.length) entry.files.clear();
    },
    reset(): void {
      held.clear();
    }
  };
}

export type QuestionFiles = ReturnType<typeof createQuestionFiles>;
