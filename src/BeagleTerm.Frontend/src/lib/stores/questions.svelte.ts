/**
 * What needs the user: each daemon's own list, with what only this window sees (`utils/needs-you-list.ts`), the one list behind
 * the bar's count, the panel, the Inbox and the planning pages (`needs-you.svelte.ts`); and this window's ROUND through it:
 * which come first and which were skipped. The window's one panel (NoticeColumn) lists and draws them and asks the round what
 * comes next (`nextAfter`).
 *
 * What comes next is ONE rule, `nextActiveQuestion` (`utils/question-round.ts`), shared with the phone.
 * Skips live here only: this window's UI state, never an answer, never sent, never marking anything
 * read. A skipped question keeps its attention everywhere and is still counted.
 *
 * Created on first use from a component's script, like the Inbox it reads (it derives from the rail
 * graph, which must exist first).
 */
import { untrack } from 'svelte';
import { asksUser } from './post-model';
import { notices } from './posts.svelte';
import { reviews } from './reviews.svelte';
import { surfaces } from './surfaces.svelte';
import { inboxStore, waitingUnplaced } from './inbox.svelte';
import { interruptions } from './interruptions.svelte';
import { railClock } from './rail.svelte';
import { noticeColumn } from './notice-column.svelte';
import { planView } from './plan-view.svelte';
import { hostKeyOfRoute, hostLinks } from './host-links.svelte';
import { needsYou } from './needs-you.svelte';
import { clearedAsks } from './cleared-asks.svelte';
import { createSource, REQUEST_TIMEOUT_MS } from './plan-source.svelte';
import { processStore } from './process.svelte';
import { tryRequest } from './rpc';
import { unplacedStore } from './unplaced.svelte';
import { processActivity } from './process-activity.svelte';
import { turnOutcomes } from './turn-outcomes.svelte';
import { heldSignature, idsOf, look, needsYouFrom, NOTHING_SEEN, ownOrRead, type AskedAttention, type Seen } from '$lib/utils/needs-you-list';
import { parseAttention, parseHosts } from '$lib/utils/project-plan-parse';
import { questionsFrom, type QuestionItem } from '$lib/utils/questions';
import { withEffectRoot } from '$lib/utils/effect-root.svelte';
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
    accountPrompt: (id) => processActivity.telemetryCell(id)?.prompt,
    isHidden: (key) => clearedAsks.has(key)
  }));
  const items = $derived(list.waits.map((w) => w.question));
  const keys = $derived(items.map((q) => q.key));

  /** Skipped this round, oldest skip first. */
  let skipped = $state<string[]>([]);
  /** The order, and its group, when the question the panel shows last asked: places it once it is gone. */
  let was: { key: string; order: string[]; group: string | null } | null = null;

  /** This round's order: not skipped first (priority order), then skipped (skip order). */
  const order = $derived(roundOrder(keys, skipped));

  // A round that ran out of questions starts the next one with nothing skipped.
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
      const shown = items.find((q) => q.key === noticeColumn.shownKey);
      const now = keys;
      untrack(() => {
        if (shown) was = { key: shown.key, order: now, group: shown.group };
        if (now.length === 0 && skipped.length) skipped = [];
      });
    });
  });

  const ordered = $derived(order.map((k) => items.find((q) => q.key === k)!).filter(Boolean));

  /** The next question after `key` in this round (it moved to the back first when `skip`), or null. */
  function nextAfter(key: string | null, opts: { skip?: boolean; only?: (q: QuestionItem) => boolean } = {}): QuestionItem | null {
    const nextSkipped = opts.skip && key ? withSkipped(skipped, key) : skipped;
    if (opts.skip && key) skipped = nextSkipped;
    const pool = opts.only ? items.filter(opts.only) : items;
    const last = was && key === was.key ? was : null;
    const group = items.find((q) => q.key === key)?.group ?? last?.group ?? null;
    const next = nextActiveQuestion({ items: pool, skipped: nextSkipped, current: key, currentGroup: group, previous: last?.order ?? keys });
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
    /** Whether `key` was skipped this round. */
    isSkipped(key: string): boolean {
      return skipped.includes(key);
    },
    /** The user asks for a question: the panel shows it (else the first of this round) and takes the keyboard. */
    show(key?: string, from?: HTMLElement | null): void {
      const q = items.find((i) => i.key === (key ?? order[0]));
      if (!q) return;
      // The panel stands beside the desktops, which a planning page hides.
      planView.close();
      if (q.kind === 'post' ? noticeColumn.open(q.post) : noticeColumn.openOther(q.key)) noticeColumn.enter(from);
    },
    nextAfter,
    /** Test seam. */
    reset(): void {
      skipped = [];
      was = null;
    }
  };
}

let store: ReturnType<typeof createQuestions> | null = null;

export function questionsStore(): ReturnType<typeof createQuestions> {
  store ??= withEffectRoot(createQuestions).value;
  return store;
}
