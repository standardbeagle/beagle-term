import { flushSync } from 'svelte';
import { asks, onlyInforms, versionsOf } from '$lib/stores/post-model';
import type { MobileTransport } from './transport';
import { notSentAway } from '$lib/stores/given-list.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { ownActs } from '$lib/utils/question-hold.svelte';
import { clearsByReading, waitOf, dismissible, type InboxRow, rowInforms } from './inbox-model';
import type { InboxHosts } from './inbox-hosts.svelte';
import type { InboxPosts } from './inbox-posts.svelte';
import type { InboxRows } from './inbox-rows.svelte';
import type { InboxTerminals } from './inbox-terminals.svelte';

/** How long a swiped-away row waits, with Undo, before it is cleared on its host. */
export const UNDO_MS = 5000;

/** A swipe-cleared row, or all that "Dismiss all" took, still within its Undo window. */
export interface PendingClear {
  key: string;
  /** What the snackbar says. */
  text: string;
}

/** The daemon has not said which question it waits on: a new wait it has not looked at yet, or a server from before it did. */
const ASK_NOT_NAMED = 'Its session server has not said yet which question this is. Try again in a moment. If that keeps happening, update the server.';

interface ClearsOptions {
  transport: MobileTransport;
  hosts: InboxHosts;
  /** Each row's own state (busy, its refusal). */
  marks: InboxRows;
  posts: InboxPosts;
  terminals: InboxTerminals;
  stopped: () => boolean;
}

/** Clearing rows on their hosts, a swiped one after its Undo window. */
export function createInboxClears({ transport, hosts: { isOffline }, marks, posts, terminals, stopped }: ClearsOptions) {
  /** Swiped-away rows within their Undo window, oldest first; hidden from the inbox until cleared or undone. */
  let pending = $state<PendingClear[]>([]);
  /** What is on its way to its host after that: out of view, and past undoing. */
  let leaving = $state.raw<readonly InboxRow[]>([]);
  const pendingRows = new Map<string, { rows: readonly InboxRow[]; still: (r: InboxRow) => boolean; timer: ReturnType<typeof setTimeout> }>();

  /**
   * Clears rows on their hosts: posts with one `post:dismiss` per host, questions that still wait with one `post:read`
   * (their agent hears nothing), ended turns with `process:settle-outcome` each, a waiting terminal's ask with
   * `process:set-attention` each. A row is dropped here only once its host took the clear; one that was refused keeps its
   * row, with the refusal on it. Resolves to the first refusal in words, or null.
   */
  async function clear(rows: readonly InboxRow[]): Promise<string | null> {
    // One asked anew while Undo was offered is not the one that was swiped away. Asked anew after this, its host leaves it (`versionsOf`).
    const todo = rows.filter((r) => dismissible(r) && !marks.status(r.key)?.busy && (r.kind !== 'post' || posts.isStillShown(r.post)));
    if (!todo.length) return null;
    for (const r of todo) marks.setRow(r.key, { busy: true, error: null });
    flushSync();
    const byHost = new Map<string, { sessionManagerId: string; method: 'post:read' | 'post:dismiss'; closed: boolean; group: Array<Extract<InboxRow, { kind: 'post' }>> }>();
    const outcomes: Array<Extract<InboxRow, { kind: 'outcome' }>> = [];
    const asks: Array<Extract<InboxRow, { kind: 'terminal' }>> = [];
    for (const r of todo) {
      if (r.kind === 'post') {
        const { sessionManagerId } = r.post;
        const method = clearsByReading(r) ? 'post:read' : 'post:dismiss';
        // Shown as done: one that has asked again since, under the same id, is not dismissed with it.
        const closed = method === 'post:dismiss' && r.section === 'done';
        const key = `${method} ${closed} ${sessionManagerId}`;
        byHost.set(key, { sessionManagerId, method, closed, group: [...(byHost.get(key)?.group ?? []), r] });
      } else if (r.kind === 'outcome') outcomes.push(r);
      else if (r.kind === 'terminal') asks.push(r);
    }
    let refused: string | null = null;
    const settleRows = (group: readonly InboxRow[], error: string | null) => {
      for (const r of group) marks.setRow(r.key, error ? { busy: false, error } : null);
      if (error) refused ??= error;
    };
    await Promise.all([
      ...[...byHost.values()].map(async ({ sessionManagerId, method, closed, group }) => {
        const ids = group.map((r) => r.post.id);
        // The ask as it is now: one that comes up while the host answers is not the one these rows showed.
        const waits = group.flatMap((r) => {
          const a = r.post.from.processId ? terminals.activity[r.post.from.processId] : undefined;
          const ask = method === 'post:read' ? waitOf(r.post, a) : null;
          return a && ask !== null ? [{ a, ask }] : [];
        });
        if (isOffline(group[0].post.hostKey)) return settleRows(group, notSentAway(hostLabelOf(group[0].post.hostKey)));
        const outcome = await transport.request<{ ids?: unknown }>(method, {
          ...(sessionManagerId ? { sessionManagerId } : {}),
          ids,
          ...versionsOf(group.map((r) => r.post)),
          ...(method === 'post:read' ? { clear: true } : {}),
          ...(closed ? { closed: true } : {})
        });
        if (stopped()) return;
        if (!outcome.ok) return settleRows(group, outcome.error.message);
        const shown = group.map((r) => r.post);
        if (method === 'post:read') posts.markReadHere(shown);
        else {
          const gone = outcome.value?.ids;
          posts.dropDismissed(closed && Array.isArray(gone) ? shown.filter((p) => gone.includes(p.id)) : shown);
        }
        // Refused, the terminal's wait stays, and gets its own row to clear.
        await Promise.all(waits.map(({ a, ask }) => terminals.setAttention(a, { clear: ask })));
        settleRows(group, null);
      }),
      ...outcomes.map(async (r) => {
        const route = terminals.terminalRoute(r.activity);
        const outcome = await transport.request('process:settle-outcome', {
          processId: r.activity.processId,
          // The outcome this phone showed: a turn that ended since is news, and is not settled with it.
          ...(r.activity.outcome ? { at: r.activity.outcome.at } : {}),
          ...(route ? { sessionManagerId: route } : {})
        });
        if (stopped()) return;
        if (!outcome.ok) return settleRows([r], outcome.error.message);
        terminals.dropOutcome(r.activity.processId);
        settleRows([r], null);
      }),
      ...asks.map(async (r) => {
        const ask = r.activity.attention?.ask ?? null;
        settleRows([r], ask === null ? ASK_NOT_NAMED : await terminals.setAttention(r.activity, { clear: ask }));
      })
    ]);
    if (!stopped()) flushSync();
    return refused;
  }

  /** The rows gone from view: their Undo is offered, or their host has yet to answer. */
  const pendingKeys = (): Set<string> =>
    new Set([...pending.flatMap((p) => { const held = pendingRows.get(p.key); return held ? held.rows.filter(held.still) : []; }), ...leaving].map((r) => r.key));

  /** Takes rows out of view and clears them on their hosts after `UNDO_MS`, those that are `still` what was taken. One Undo for all. */
  function holdClear(key: string, rows: readonly InboxRow[], text: string, still: (r: InboxRow) => boolean = () => true): void {
    pendingRows.set(key, { rows, still, timer: setTimeout(() => commitPending(key), UNDO_MS) });
    pending = [...pending, { key, text }];
    for (const r of rows) ownActs.mark(r.key);
    flushSync();
  }

  /** Redrawn under its id, or asking since: it says something the user has not seen. */
  function unchanged(r: InboxRow): boolean {
    const p = r.kind === 'post' ? posts.all[r.post.id] : undefined;
    return !!p && onlyInforms(p) && p.updatedAt === (r as Extract<InboxRow, { kind: 'post' }>).post.updatedAt;
  }

  /** Clears a swiped row once its Undo window has passed (or at once, when the store stops). */
  function commitPending(key: string): void {
    const held = pendingRows.get(key);
    if (!held) return;
    clearTimeout(held.timer);
    pendingRows.delete(key);
    pending = pending.filter((p) => p.key !== key);
    const going = held.rows.filter(held.still);
    leaving = [...leaving, ...going];
    // Each host by itself: one that is slow keeps nothing of the others out of view.
    const hostOf = (r: InboxRow) => (r.kind === 'post' ? r.post.sessionManagerId : null);
    for (const host of new Set(going.map(hostOf))) {
      const group = going.filter((r) => hostOf(r) === host);
      void clear(group).finally(() => {
        if (stopped()) return;
        leaving = leaving.filter((r) => !group.includes(r));
        flushSync();
      });
    }
    if (!stopped()) flushSync();
  }

  function pendingText(row: InboxRow): string {
    return row.kind === 'outcome' ? 'Marked as read' : 'Cleared';
  }

  return {
    clear, pendingKeys,
    /**
     * A swipe: the row leaves the view at once and is cleared on its host after `UNDO_MS`, unless `undoClear` takes
     * it back first. Every message can be swiped, a waiting question too (it leaves Needs you, unanswered).
     */
    swipeClear(row: InboxRow): void {
      if (!dismissible(row) || pendingRows.has(row.key) || marks.status(row.key)?.busy) return;
      holdClear(row.key, [row], pendingText(row));
    },
    /** "Dismiss all": the rows that only want to be read, as one swipe with one Undo. The window's rule (`onlyInforms`). */
    dismissAll(rows: readonly InboxRow[]): void {
      const todo = rows.filter((r) => rowInforms(r) && !marks.status(r.key)?.busy);
      if (todo.length) holdClear(`all:${todo[0].key}`, todo, `${todo.length} ${todo.length === 1 ? 'notice' : 'notices'} dismissed`, unchanged);
    },
    /** Undo a swipe still within its window: the row comes back, nothing was sent. */
    undoClear(key: string): void {
      const held = pendingRows.get(key);
      if (!held) return;
      clearTimeout(held.timer);
      pendingRows.delete(key);
      pending = pending.filter((p) => p.key !== key);
      for (const r of held.rows) ownActs.mark(r.key);
      flushSync();
    },
    /** Swiped rows within their Undo window, oldest first. */
    get pending(): readonly PendingClear[] {
      return pending;
    },
    /** Clears what is still within its Undo window, now. */
    commitAll(): void {
      for (const key of [...pendingRows.keys()]) commitPending(key);
    }
  };
}
