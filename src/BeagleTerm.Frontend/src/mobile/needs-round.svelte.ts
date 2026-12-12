/**
 * The phone's round through Needs you — the same round the window keeps (`lib/stores/questions.svelte.ts`),
 * over the phone's rows, by the same rule (`nextActiveQuestion`, `lib/utils/question-round.ts`): which row is
 * the current panel, which were skipped. Answering or dismissing the current row makes the next active one
 * current; Skip moves it to the back of the round; once only skipped rows are left the round comes back to
 * them. Skips are this page's alone: nothing is sent, nothing is marked read, and the row stays in Needs you.
 */
import { untrack } from 'svelte';
import type { InboxRow } from './inbox-model';
import { nextActiveQuestion, roundOrder, skippedCount, withSkipped, type RoundItem } from '$lib/utils/question-round';

const groupOf = (r: InboxRow): string | null => (r.kind === 'post' ? r.post.windowKey || null : null);

export function createNeedsRound(rows: () => readonly InboxRow[]) {
  const items = $derived<RoundItem[]>(rows().map((r) => ({ key: r.key, group: groupOf(r) })));
  const keys = $derived(items.map((i) => i.key));
  let currentKey = $state<string | null>(null);
  let skipped = $state<string[]>([]);
  /** Rows were answered since the page opened and none is left: "All caught up". */
  let cleared = $state(false);
  let previous: string[] = [];
  let previousGroup: string | null = null;

  const order = $derived(roundOrder(keys, skipped));
  const resolved = $derived.by((): string | null => {
    if (!keys.length) return null;
    if (currentKey && keys.includes(currentKey)) return currentKey;
    if (!currentKey) return order[0] ?? null;
    return nextActiveQuestion({ items, skipped, current: currentKey, currentGroup: previousGroup, previous }).key;
  });

  const stop = $effect.root(() => {
    $effect(() => {
      const key = resolved;
      const now = keys;
      untrack(() => {
        if (key !== null) {
          if (key !== currentKey) currentKey = key;
          previous = now;
          previousGroup = items.find((i) => i.key === key)?.group ?? null;
          cleared = false;
        } else if (currentKey !== null && now.length === 0) {
          cleared = true;
          currentKey = null;
          skipped = [];
        }
      });
    });
  });

  return {
    /** Stops following the rows (the section unmounted). */
    destroy: stop,
    /** The current row's key. */
    get current(): string | null {
      return resolved;
    },
    /** The rows' keys in this round's order: not skipped, then skipped. */
    get order(): string[] {
      return order;
    },
    /** 0-based place of the current row in the round. */
    get index(): number {
      return resolved ? order.indexOf(resolved) : -1;
    },
    get count(): number {
      return keys.length;
    },
    get skippedCount(): number {
      return skippedCount(keys, skipped);
    },
    get caughtUp(): boolean {
      return cleared && keys.length === 0;
    },
    isSkipped(key: string): boolean {
      return skipped.includes(key);
    },
    /** Makes `key` the current row (a tap, a focus). */
    select(key: string): void {
      if (keys.includes(key)) currentKey = key;
    },
    /** Next / previous in the round, wrapping. */
    step(delta: 1 | -1): void {
      if (!order.length) return;
      const at = Math.max(0, resolved ? order.indexOf(resolved) : 0);
      currentKey = order[(at + delta + order.length) % order.length];
    },
    goTo(i: number): void {
      if (!order.length) return;
      currentKey = order[Math.min(order.length - 1, Math.max(0, i))];
    },
    /** Skip the current row (or `key`): to the back of the round, the next one current. */
    skip(key: string | null = resolved): void {
      if (!key) return;
      skipped = withSkipped(skipped, key);
      currentKey = nextActiveQuestion({ items, skipped, current: key, previous: keys }).key ?? key;
    }
  };
}

export type NeedsRound = ReturnType<typeof createNeedsRound>;
