/**
 * How many messages wait UNREAD in each terminal's mailbox (`msg.send`, `beaglectl msg send`, the fake tmux's
 * `send-message`, BeagleTerm's own alerts), for the one mark every view shows (CountMark).
 *
 * The daemon owns the mailbox and what "read" means; this store holds its latest word per process and decides nothing.
 * It says the count on every `process:activity` and in the listing a page asks for on connect, so a reload is right at
 * once and the mark goes when the agent reads its mail, however it read it. The bodies are asked for when the user
 * looks (`load`), and looking never takes a message from the agent.
 *
 * A host whose daemon predates the count pushes activity without it. Its listing is filled by the backend from that
 * daemon's directory; after that, a message arriving, or the terminal doing anything while some are unread, asks the
 * daemon again. The number shown is always one a daemon gave, never a count of arrivals.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { on } from './messages';
import { tryRequest } from './rpc';
import { readMessages, unreadOf, type WaitingMessage } from '$lib/utils/unread-messages';

interface ActivityFrame {
  processId?: string;
  sessionManagerId?: string | null;
  sessionId?: string | null;
  mail?: unknown;
  gone?: boolean;
}

interface MessagesReply {
  unread?: unknown;
  messages?: unknown;
}

export type LoadedMessages = { ok: true; messages: WaitingMessage[] } | { ok: false; error: string };

function createProcessMessagesStore() {
  const counts = new SvelteMap<string, number>();
  /** The session manager each process's host is addressed through. */
  const via = new Map<string, string>();
  /** Processes whose daemon says the count itself: nothing is asked about them. */
  const told = new Set<string>();
  /** When each count was last set, on a counter: an answer asked for before that is stale. */
  const setAt = new Map<string, number>();
  const asking = new Set<string>();
  const again = new Set<string>();
  let clock = 0;
  let unsubs: Array<() => void> = [];

  function set(id: string, unread: number) {
    setAt.set(id, ++clock);
    if ((counts.get(id) ?? 0) === unread) return;
    if (unread > 0) counts.set(id, unread);
    else counts.delete(id);
    flushSync();
  }

  function route(id: string, sessionManagerId: string | null | undefined) {
    if (sessionManagerId && !via.has(id)) via.set(id, sessionManagerId);
  }

  function activity(p: ActivityFrame) {
    const id = p?.processId;
    if (!id) return;
    if (p.gone) {
      exited(id);
      return;
    }
    route(id, p.sessionManagerId ?? p.sessionId);
    const unread = unreadOf(p.mail);
    if (unread !== null) {
      told.add(id);
      set(id, unread);
    } else if (!told.has(id) && counts.has(id)) void ask(id);
  }

  /** A message reached a process this window holds. A daemon that counts says the number itself. */
  function arrived(p: { toProcessId?: string | null; mode?: string; sessionManagerId?: string | null; sessionId?: string | null }) {
    const id = p?.toProcessId;
    // A typed message is on the terminal's own screen: it never waits in the mailbox.
    if (!id || p.mode === 'typed' || told.has(id)) return;
    route(id, p.sessionManagerId ?? p.sessionId);
    void ask(id);
  }

  async function request(id: string): Promise<LoadedMessages> {
    const asked = clock;
    const sessionManagerId = via.get(id);
    const outcome = await tryRequest<MessagesReply>('process:messages', { processId: id, ...(sessionManagerId ? { sessionManagerId } : {}) });
    if (!outcome.ok) return { ok: false, error: outcome.error.message };
    const unread = unreadOf({ unread: outcome.value.unread });
    if (unread !== null && (setAt.get(id) ?? 0) <= asked) set(id, unread);
    return { ok: true, messages: readMessages(outcome.value.messages) };
  }

  /** One question at a time per process; what happened meanwhile asks once more. */
  async function ask(id: string): Promise<void> {
    if (asking.has(id)) {
      again.add(id);
      return;
    }
    asking.add(id);
    try {
      do {
        again.delete(id);
        await request(id);
      } while (again.has(id));
    } finally {
      asking.delete(id);
    }
  }

  function exited(id: string) {
    via.delete(id);
    told.delete(id);
    setAt.delete(id);
    if (counts.delete(id)) flushSync();
  }

  return {
    /** Messages unread across these processes (the terminals one row, card or pane stands for). Reactive. */
    unread(ids: string | null | undefined | readonly (string | null | undefined)[]): number {
      let n = 0;
      for (const id of new Set(Array.isArray(ids) ? ids : [ids])) if (id) n += counts.get(id) ?? 0;
      return n;
    },
    /** What waits for one terminal, to show. Nothing is consumed. */
    load: request,
    /** Where a listing about to be asked for stands: pass it back to `listed`. */
    mark(): number {
      return clock;
    },
    /** A host's listing row; a push that landed after it was asked for wins. */
    listed(row: ActivityFrame, sessionManagerId: string, askedAt: number) {
      const id = row?.processId;
      const unread = unreadOf(row?.mail);
      if (!id) return;
      via.set(id, sessionManagerId);
      if (unread !== null && (setAt.get(id) ?? 0) <= askedAt) set(id, unread);
    },
    activity,
    arrived,
    /** The process ended: what it was sent goes with it, as its mailbox does on the daemon. */
    exited,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<ActivityFrame>('process:activity', activity),
        on<{ toProcessId?: string | null; mode?: string }>('process:message', arrived),
        on<{ processId?: string }>('process:exited', (p) => p?.processId && exited(p.processId))
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      counts.clear();
      via.clear();
      told.clear();
      setAt.clear();
      asking.clear();
      again.clear();
    }
  };
}

export const processMessages = createProcessMessagesStore();
processMessages.start();
