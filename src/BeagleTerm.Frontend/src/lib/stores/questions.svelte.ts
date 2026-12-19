/**
 * The questions waiting on the user, from every source (`questionsFrom` in `utils/questions.ts`), and
 * this window's ROUND through them: which one is on screen, which ones were skipped. The top bar's pill
 * shows the count and opens the queue; the queue pages through them and draws each with the renderer
 * its source already has. The notice column and the interview popup ask the same round what comes
 * next (`nextAfter`, `advanceFrom`), so answering, dismissing or skipping a question anywhere in the
 * window leads to the same next one.
 *
 * What comes next is ONE rule, `nextActiveQuestion` (`utils/question-round.ts`), shared with the phone.
 * Skips live here only — this window's UI state, never an answer, never sent, never marking anything
 * read: a skipped question keeps its attention everywhere and is still counted by the pill.
 *
 * Created on first use from a component's script, like the Inbox it reads (it derives from the rail
 * graph, which must exist first).
 */
import { untrack } from 'svelte';
import { notices } from './posts.svelte';
import { reviews } from './reviews.svelte';
import { inboxStore } from './inbox.svelte';
import { railClock } from './rail.svelte';
import { questionsFrom, type QuestionItem } from '$lib/utils/questions';
import { nextActiveQuestion, roundOrder, skippedCount, withSkipped } from '$lib/utils/question-round';

function createQuestions() {
  const inbox = inboxStore();
  const items = $derived<QuestionItem[]>(questionsFrom({
    posts: notices.questions,
    surfaces: reviews.pending,
    needs: inbox.lists.needs,
    now: railClock.now
  }));
  const keys = $derived(items.map((q) => q.key));

  let open = $state(false);
  /** The key of the question on screen. Held by key, so answering one moves to the next in place. */
  let currentKey = $state<string | null>(null);
  /** Skipped this round, oldest skip first. */
  let skipped = $state<string[]>([]);
  /** The order, and the on-screen question's group, when it was last on screen: places it once it is gone. */
  let previous: string[] = [];
  let previousGroup: string | null = null;

  /** This round's order: not skipped first (priority order), then skipped (skip order). */
  const order = $derived(roundOrder(keys, skipped));

  const resolvedKey = $derived.by((): string | null => {
    if (items.length === 0) return null;
    if (currentKey && keys.includes(currentKey)) return currentKey;
    if (!currentKey) return order[0] ?? null;
    // Answered or dismissed (here or anywhere else): the next active one takes its place.
    return nextActiveQuestion({ items, skipped, current: currentKey, currentGroup: previousGroup, previous }).key;
  });

  // Pin what is shown, and remember where it stood, so a question arriving later never moves the
  // queue under the user. A round that ran out of questions starts the next one with nothing skipped.
  $effect.root(() => {
    $effect(() => {
      const key = resolvedKey;
      const now = keys;
      untrack(() => {
        if (key !== null && key !== currentKey) currentKey = key;
        if (key !== null) {
          previous = now;
          previousGroup = items.find((q) => q.key === key)?.group ?? null;
        }
        if (now.length === 0 && skipped.length) skipped = [];
      });
    });
  });

  const index = $derived(resolvedKey ? order.indexOf(resolvedKey) : -1);
  const ordered = $derived(order.map((k) => items.find((q) => q.key === k)!).filter(Boolean));

  /** The next question after `key` in this round (it moved to the back first when `skip`), or null. */
  function nextAfter(key: string | null, opts: { skip?: boolean; only?: (q: QuestionItem) => boolean } = {}): QuestionItem | null {
    const nextSkipped = opts.skip && key ? withSkipped(skipped, key) : skipped;
    if (opts.skip && key) skipped = nextSkipped;
    const pool = opts.only ? items.filter(opts.only) : items;
    const group = items.find((q) => q.key === key)?.group ?? (key === currentKey ? previousGroup : null);
    const next = nextActiveQuestion({ items: pool, skipped: nextSkipped, current: key, currentGroup: group, previous: keys });
    return next.key ? items.find((q) => q.key === next.key) ?? null : null;
  }

  return {
    /** Every question asking, in this round's order. */
    get items(): QuestionItem[] {
      return ordered;
    },
    get count(): number {
      return items.length;
    },
    /** How many questions this round skipped that still ask. */
    get skippedCount(): number {
      return skippedCount(keys, skipped);
    },
    /** Whether the queue is up: with a question, or saying "All caught up" after the last one went. */
    get open(): boolean {
      return open;
    },
    /** The queue is up and nothing is left to answer. */
    get caughtUp(): boolean {
      return open && items.length === 0;
    },
    get index(): number {
      return index;
    },
    get current(): QuestionItem | null {
      return resolvedKey ? items.find((q) => q.key === resolvedKey) ?? null : null;
    },
    /** Whether `key` was skipped this round. */
    isSkipped(key: string): boolean {
      return skipped.includes(key);
    },
    /** Opens the queue, at `key` when given, else at the first of this round (skipped ones last). */
    show(key?: string): void {
      currentKey = key ?? order[0] ?? null;
      open = items.length > 0;
    },
    /** Steps through the round, wrapping. Moving around answers nothing and skips nothing. */
    step(delta: 1 | -1): void {
      if (order.length === 0) return;
      currentKey = order[(Math.max(0, index) + delta + order.length) % order.length];
    },
    /** To the question at `i` in this round's order (Home / End). */
    goTo(i: number): void {
      if (order.length === 0) return;
      currentKey = order[Math.min(order.length - 1, Math.max(0, i))];
    },
    /**
     * Skip: the question on screen goes to the back of this round, unanswered and still asking, and
     * the next active one opens. Nothing is sent and nothing is marked read.
     */
    skip(): void {
      const cur = resolvedKey;
      if (!cur) return;
      const next = nextAfter(cur, { skip: true });
      currentKey = next?.key ?? cur;
    },
    nextAfter,
    /**
     * After a question was answered, dismissed or skipped somewhere else in the window (the interview
     * popup): opens the queue on the next active question, if there is one. Returns whether it did.
     */
    advanceFrom(key: string, opts: { skip?: boolean } = {}): boolean {
      const next = nextAfter(key, opts);
      if (!next) return false;
      currentKey = next.key;
      open = true;
      return true;
    },
    /** "Not now": the questions stay, and so do this round's skips. */
    close(): void {
      open = false;
    },
    /** Test seam. */
    reset(): void {
      open = false;
      currentKey = null;
      skipped = [];
      previous = [];
      previousGroup = null;
    }
  };
}

let store: ReturnType<typeof createQuestions> | null = null;

export function questionsStore(): ReturnType<typeof createQuestions> {
  if (!store) store = createQuestions();
  return store;
}
