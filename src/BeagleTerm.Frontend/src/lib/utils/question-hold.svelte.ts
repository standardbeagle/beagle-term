/**
 * A press meant for one question must never answer another.
 *
 * Every place that shows questions one after the other (the panel, an agent's pinned notes, the phone's
 * Needs you) puts the next one where the last one was. When this page answered, that is the point. When the question went
 * by itself (answered in another window or on the phone, taken back, asked anew under the same id), the user's Enter, number
 * or tap can be on its way already, and the next question's recommended option is picked for them. So for a moment
 * after such a change nothing that is pressed on the question counts, and the page says that it changed. Where a question
 * only came in (none was shown before it, or it came in above), it is said once a press was in fact dropped.
 *
 * A held Enter, or the second press of a double click, that carries over from this page's own answer is not an answer to
 * the next question either.
 *
 * Model: `question-under-the-press`.
 */
import type { Post } from '$lib/stores/post-model';
import { draftKeyOf } from '$lib/stores/post-drafts';

/** Longer than a press already on its way, shorter than reading the question that came. */
export const HOLD_MS = 700;
/** How long the page says that the question changed. */
export const SAY_MS = 6000;

/** What a question is to someone about to press: a post asked anew under the same id is another one. */
export const askedAs = (p: Pick<Post, 'hostKey' | 'id' | 'postedAt'>): string => draftKeyOf(p);

/** The same for a surface that is shown as a question of its own (a host from before posts, a panel with buttons). */
export const surfaceAskedAs = (s: { sessionManagerId: string; ownerProcessId: string; id: string }): string =>
  `surface\u0000${s.sessionManagerId}\u0000${s.ownerProcessId}\u0000${s.id}`;

const MAX_OWN = 128;
/** A press leads to what comes next within this. A panel whose button leaves it open may go by itself much later. */
const OWN_MS = 10_000;
const own = new Map<string, number>();
/** The questions this page answered or closed itself, from the press on. */
export const ownActs = {
  mark(as: string): void {
    own.delete(as);
    own.set(as, Date.now());
    for (const oldest of own.keys()) {
      if (own.size <= MAX_OWN) break;
      own.delete(oldest);
    }
  },
  /** It was refused: the question still waits, and may yet go some other way. */
  undo: (as: string): void => void own.delete(as),
  has: (as: string): boolean => Date.now() - (own.get(as) ?? -Infinity) < OWN_MS
};

export interface ShownQuestion {
  /** Its place in the list it is shown from. */
  key: string;
  /** {@link askedAs}, or the key where there is no post. */
  as: string;
}

export function createQuestionHold() {
  let changedAt = -Infinity;
  let held = false;
  let said = $state(false);
  let was: ShownQuestion | null | undefined;

  /** Another question took the place of the one on screen, not by the user's moving there. */
  function replaced(byThisPage: boolean, say = true): void {
    changedAt = Date.now();
    held = !byThisPage;
    said = held && say;
  }

  /** The user chose what is on screen now: a press is meant for it, but not the second one of the double click that chose it. */
  function chosen(): void {
    changedAt = Date.now();
    held = false;
    said = false;
  }

  function blocks(e: Event): boolean {
    const repeats = (e as Partial<KeyboardEvent>).repeat === true;
    if (repeats) return true;
    if (Date.now() - changedAt >= HOLD_MS) return false;
    if (held) {
      said = true;
      return true;
    }
    return e.type === 'click' && (e as Partial<MouseEvent>).detail! > 1;
  }

  return {
    replaced,
    chosen,
    /** For a place that shows one question: called with each one shown. One still waiting was left by the user. */
    shows(now: ShownQuestion | null, waits: (key: string) => boolean): void {
      const before = was;
      was = now;
      if (before === undefined || !now || before?.as === now.as) return;
      if (before && before.key !== now.key && waits(before.key)) {
        said = false;
        return;
      }
      replaced(!!before && ownActs.has(before.as), !!before);
    },
    /** Whether a press now may have been meant for the question before. */
    blocks,
    /**
     * The same for a panel key: only one that acts on the question. Enter on a button that is no option presses that button and
     * nothing else, so its own click is judged ({@link stopClick}): it may be the one that closes the panel, or leaves a page.
     */
    blocksKey(e: KeyboardEvent, action: string, onOption: boolean): boolean {
      if (!ACTS.has(action)) return false;
      if (action === 'confirm' && !e.repeat && !onOption && document.activeElement instanceof HTMLButtonElement) return false;
      return blocks(e);
    },
    /**
     * A click on the question's card (mouse, tap, or the keyboard's own on a button): stopped before it reaches anything.
     * A button that only opens the questions, or belongs to the page above them, answers none, and is let through.
     */
    stopClick(e: Event): void {
      if ((e.target as Element | null)?.closest?.('[aria-haspopup="dialog"], [data-answers-nothing]')) return;
      if (!blocks(e)) return;
      e.preventDefault();
      e.stopPropagation();
    },
    /** Whether to say that the question changed. */
    get said(): boolean {
      return said;
    },
    saidIt(): void {
      said = false;
    }
  };
}

export type QuestionHold = ReturnType<typeof createQuestionHold>;

/** The panel keys that act on the question shown, as opposed to moving, closing or helping. */
const ACTS = new Set(['pick', 'confirm', 'submit-text', 'dismiss', 'mark-read']);
