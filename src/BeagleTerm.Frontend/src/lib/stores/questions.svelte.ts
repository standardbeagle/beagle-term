/**
 * The questions waiting on the user, from every source (`questionsFrom` in `utils/questions.ts`), and
 * the queue popup's place in them. The top bar's pill shows the count and opens the queue; the queue
 * pages through them oldest first and draws each with the renderer its source already has.
 *
 * Created on first use from a component's script, like the Inbox it reads (it derives from the rail
 * graph, which must exist first).
 */
import { notices } from './posts.svelte';
import { reviews } from './reviews.svelte';
import { inboxStore } from './inbox.svelte';
import { railClock } from './rail.svelte';
import { questionsFrom, type QuestionItem } from '$lib/utils/questions';

function createQuestions() {
  const inbox = inboxStore();
  const items = $derived<QuestionItem[]>(questionsFrom({
    posts: notices.questions,
    surfaces: reviews.pending,
    needs: inbox.lists.needs,
    now: railClock.now
  }));

  let open = $state(false);
  /** The key of the question on screen. Held by key, so answering one moves to the next in place. */
  let currentKey = $state<string | null>(null);

  const index = $derived.by(() => {
    if (items.length === 0) return -1;
    const at = currentKey ? items.findIndex((q) => q.key === currentKey) : -1;
    return at >= 0 ? at : 0;
  });

  return {
    get items(): QuestionItem[] {
      return items;
    },
    get count(): number {
      return items.length;
    },
    get open(): boolean {
      return open && items.length > 0;
    },
    get index(): number {
      return index;
    },
    get current(): QuestionItem | null {
      return index >= 0 ? items[index] : null;
    },
    /** Opens the queue, at `key` when given, else at the question that has waited longest. */
    show(key?: string): void {
      currentKey = key ?? items[0]?.key ?? null;
      open = true;
    },
    /** Steps through the queue, wrapping. */
    step(delta: 1 | -1): void {
      if (items.length === 0) return;
      currentKey = items[(index + delta + items.length) % items.length].key;
    },
    /** "Not now": the questions stay. */
    close(): void {
      open = false;
    },
    /** Test seam. */
    reset(): void {
      open = false;
      currentKey = null;
    }
  };
}

let store: ReturnType<typeof createQuestions> | null = null;

export function questionsStore(): ReturnType<typeof createQuestions> {
  if (!store) store = createQuestions();
  return store;
}
