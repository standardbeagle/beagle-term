/**
 * What waits on the user: each daemon's own list, with what only this window sees (`utils/needs-you-list.ts`), the one list
 * behind the bar's count, the Inbox and the planning pages (`needs-you.svelte.ts`), and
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
import { asksUser } from './post-model';
import { notices } from './posts.svelte';
import { reviews } from './reviews.svelte';
import { inboxStore, waitingUnplaced } from './inbox.svelte';
import { interruptions } from './interruptions.svelte';
import { railClock } from './rail.svelte';
import { hostKeyOfRoute, hostLinks } from './host-links.svelte';
import { needsYou } from './needs-you.svelte';
import { clearedAsks } from './cleared-asks.svelte';
import { createSource, REQUEST_TIMEOUT_MS } from './plan-source.svelte';
import { processStore } from './process.svelte';
import { tryRequest } from './rpc';
import { unplacedStore } from './unplaced.svelte';
import { processActivity } from './process-activity.svelte';
import { surfaces } from './surfaces.svelte';
import { turnOutcomes } from './turn-outcomes.svelte';
import { heldSignature, idsOf, look, needsYouFrom, NOTHING_SEEN, ownOrRead, type AskedAttention, type Seen } from '$lib/utils/needs-you-list';
import { parseAttention, parseHosts } from '$lib/utils/project-plan-parse';
import { questionsFrom, type QuestionItem } from '$lib/utils/questions';
import { nextActiveQuestion, roundOrder, skippedCount, withSkipped } from '$lib/utils/question-round';

/** Asked again this often besides what is pushed: a terminal's own waiting can end without a word to the window. */
const ATTENTION_POLL_MS = 15_000;

const everyPost = () => [...new Map([...notices.closed, ...notices.all].map((p) => [`${p.hostKey} ${p.id}`, p])).values()];

function hostOfTerminal(processId: string): string | null {
  const route = processStore.getProcess(processId)?.sessionManagerId;
  return (route ? hostKeyOfRoute(route) : null) ?? unplacedStore.hosts.find((h) => h.processes.some((p) => p.processId === processId))?.key ?? null;
}

function createQuestions() {
  const inbox = inboxStore();
  const held = $derived<QuestionItem[]>(questionsFrom({
    posts: notices.all.filter(asksUser),
    surfaces: reviews.pending,
    needs: inbox.seen.needs,
    whyWaits: (id) => processActivity.telemetryCell(id)?.evidence,
    now: railClock.now
  }));
  /** How many asks went out. */
  let asks = 0;
  const attention = createSource<AskedAttention>(async () => {
    const ask = ++asks;
    const r = await tryRequest<unknown>('plan:attention', {}, { timeoutMs: REQUEST_TIMEOUT_MS });
    if (!r.ok) throw r.error;
    return parseHosts(r.value, (v) => ({ ...parseAttention(v), ask }));
  }, ATTENTION_POLL_MS, { changedBy: ['backlog:changed', 'backlog:removed', 'backlog:state'] });
  const stopped = $derived(new Set(interruptions.interruptions.flatMap((i) => (i.reason === 'daemon-stopped' && i.daemonInstanceId ? [i.daemonInstanceId] : []))));
  /**
   * Every terminal at a prompt, on a desktop or not. The record keeps what a host said last while it is away, where the Inbox
   * stops listing its terminals. The window's own question on a terminal is no prompt: it must not keep one that has ended.
   */
  const prompts = $derived([
    ...processActivity.atPrompt(),
    ...waitingUnplaced().flatMap((p) => (processActivity.holds(p.daemonProcessId) === null ? [p.daemonProcessId] : []))
  ]);
  const ids = $derived(idsOf({ prompts, posts: everyPost(), surfaces: surfaces.all, held, turns: turnOutcomes.all }));
  // Plain, not reactive: read by the derivation that writes it, which gives the same again for the same ids.
  let lastSeen: Seen = NOTHING_SEEN;
  const seen = $derived((lastSeen = look(lastSeen, ids, asks)));
  const list = $derived(needsYouFrom({
    hosts: ownOrRead(attention.hosts, needsYou.read), stopped, seen, posts: everyPost(), held, hostOf: hostOfTerminal, holds: (id) => processActivity.holds(id),
    isHidden: (key) => clearedAsks.has(key)
  }));
  const items = $derived(list.waits.map((w) => w.question));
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
    $effect(() => attention.start());
    // A host that has just connected was not among those asked.
    $effect(() => untrack(() => hostLinks.onLinked(() => attention.changed())));
    // What the window hears at once (a card, an answer, a prompt) its daemons have decided anew: ask them.
    let before: string | null = null;
    $effect(() => {
      void seen;
      const now = heldSignature(ids, everyPost());
      if (before !== null && before !== now) untrack(() => attention.changed());
      before = now;
    });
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

  needsYou.provide({ list: () => list, refresh: () => attention.refresh({ anew: true }) });

  return {
    /** Every question asking, in this round's order. */
    get items(): QuestionItem[] {
      return ordered;
    },
    get count(): number {
      return items.length;
    },
    /** All that wait for the user, those too that a host counts and does not list: what the bar and the pages say. */
    get total(): number {
      return list.total;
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
