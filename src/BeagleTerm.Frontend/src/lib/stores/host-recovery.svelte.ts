/**
 * Recovery is a fact about a HOST, not about each session on it.
 *
 * Six sessions on one SSH host used to recover as six strangers. When the host's link dropped
 * (or its daemon was restarted or replaced), each terminal, PowerShell process and agent owner
 * retried on its own clock: quiet recovery spent its three attempts in ~9s while the host was
 * still in its reconnect backoff, then all six surfaced at once as "could not be verified"; and
 * when the host came back, every process sent its connect, list and attach in the same tick, and
 * each of those requests could start a bootstrap beside the reconnect loop that was already
 * running one.
 *
 * This store is the one place that knows, per connection key:
 * - whether the host is UP (`whenUp` resolves when it is; a retry waits here instead of spending
 *   an attempt against a host that cannot answer);
 * - how many recoveries are in flight against it (`run` admits {@link MAX_CONCURRENT_PER_HOST} at
 *   a time, so a host coming back is not hit by every session at once);
 * - how many sessions are still being brought back (`recovering`, for one host-level indicator
 *   instead of a spinner per pane).
 *
 * The host's state is the backend's verdict (`connection:stateChanged`), never re-derived here. A
 * key nothing has reported on — the local daemon before any event, a manager adopted from an
 * older backend — counts as up, so a page that never hears a state change behaves as before.
 */
import { hostLabelOf } from '$lib/utils/host-name';
import { on, onConnectionChange } from '$lib/stores/messages';
import { hostKeyOfRouteId, managerConnectionKey } from '$lib/utils/connection';

/** What this store needs to know about a session manager. */
export interface ManagerFacts {
  connectionKind?: string;
  connectionKey?: string;
  connectionUri?: string | null;
  hostLabel?: string;
}

/**
 * The session-manager lookup, handed in by {@link hostRecovery.init} rather than imported: the
 * interruptions store depends on this one, and importing the session-manager store here pulled
 * `rpc.ts` into every module (and every test) that reports an interruption.
 */
let lookupManager: (id: string) => ManagerFacts | undefined = () => undefined;

/** Recoveries against one host at once. Enough to overlap round trips, few enough to not stampede. */
export const MAX_CONCURRENT_PER_HOST = 2;

/**
 * How long a host may sit `disconnected` with no reconnect in progress before a waiter gives up.
 * A dropped link moves to `reconnecting` within a moment; staying disconnected means somebody
 * disconnected it, and nothing is coming back on its own.
 */
export const DISCONNECTED_GIVE_UP_MS = 20_000;

/**
 * How long a waiter puts up with SILENCE about its host. Every state the backend reports starts it
 * again: a host a terminal needs is probed for as long as it stays away (an overnight sleep is hours)
 * and reports at least every few minutes, so this only covers a loop whose end was never reported.
 */
export const HOST_WAIT_CAP_MS = 15 * 60_000;

export type HostWait = 'up' | 'failed' | 'gone' | 'timeout' | 'aborted';

type Phase = 'up' | 'down' | 'disconnected' | 'failed';

interface Waiter {
  resolve: (outcome: HostWait) => void;
  /** The host was heard from: the silence starts over. */
  heard: () => void;
}

interface HostEntry {
  phase: Phase;
  waiters: Set<Waiter>;
  /** Timer that turns a lasting `disconnected` into `gone` for the current waiters. */
  goneTimer: ReturnType<typeof setTimeout> | null;
  active: number;
  queue: (() => void)[];
}

function phaseOf(state: string): Phase {
  switch (state) {
    case 'connected': return 'up';
    case 'failed': return 'failed';
    case 'disconnected': return 'disconnected';
    default: return 'down';
  }
}

/** The connection key a session manager lives on, or undefined when this page does not know it. */
export function hostKeyOfSessionManager(sessionManagerId: string | undefined | null): string | undefined {
  if (!sessionManagerId) return undefined;
  const sm = lookupManager(sessionManagerId);
  return sm ? managerConnectionKey(sm) : hostKeyOfRouteId(sessionManagerId);
}

/** A human name for the host a session manager lives on, when this page knows one. */
export function hostLabelOfSessionManager(sessionManagerId: string | undefined | null): string | undefined {
  if (!sessionManagerId) return undefined;
  const key = hostKeyOfSessionManager(sessionManagerId);
  return key ? hostLabelOf(key, lookupManager(sessionManagerId)?.hostLabel) : undefined;
}

function createHostRecovery() {
  const hosts = new Map<string, HostEntry>();
  /** Sessions still being brought back, per host. Reactive: the connection strip reads it. */
  let recovering = $state<Record<string, number>>({});

  function entry(key: string): HostEntry {
    let e = hosts.get(key);
    if (!e) {
      e = { phase: 'up', waiters: new Set(), goneTimer: null, active: 0, queue: [] };
      hosts.set(key, e);
    }
    return e;
  }

  function settle(e: HostEntry, outcome: HostWait) {
    const waiters = [...e.waiters];
    e.waiters.clear();
    for (const w of waiters) w.resolve(outcome);
  }

  function armGone(e: HostEntry) {
    if (e.goneTimer || e.waiters.size === 0) return;
    e.goneTimer = setTimeout(() => {
      e.goneTimer = null;
      if (e.phase === 'disconnected') settle(e, 'gone');
    }, DISCONNECTED_GIVE_UP_MS);
  }

  function clearGone(e: HostEntry) {
    if (e.goneTimer) clearTimeout(e.goneTimer);
    e.goneTimer = null;
  }

  function pump(e: HostEntry) {
    while (e.active < MAX_CONCURRENT_PER_HOST && e.queue.length > 0) {
      e.active++;
      e.queue.shift()!();
    }
  }

  /** Runs admitted work in its slot (already counted in `active`) and frees the slot after. */
  async function execute(e: HostEntry, fn: () => Promise<unknown> | unknown): Promise<HostWait> {
    try {
      await fn();
    } finally {
      e.active--;
      pump(e);
    }
    return 'up';
  }

  const store = {
    /** Feeds the host's state. Wired to `connection:stateChanged` by {@link init}. */
    observe(connectionKey: string, state: string) {
      if (!connectionKey) return;
      const e = entry(connectionKey);
      e.phase = phaseOf(state);
      if (e.phase === 'disconnected') armGone(e);
      else clearGone(e);
      if (e.phase === 'up') settle(e, 'up');
      else if (e.phase === 'failed') settle(e, 'failed');
      else for (const w of e.waiters) w.heard();
    },

    /** Whether a retry against this host can be answered now. An unknown host counts as up. */
    isUp(connectionKey: string | undefined): boolean {
      if (!connectionKey) return true;
      return (hosts.get(connectionKey)?.phase ?? 'up') === 'up';
    },

    /**
     * Resolves when the host can answer: at once when it is up, when its reconnect lands, or with
     * why it never will (`failed` — the backend gave up; `gone` — disconnected and not coming
     * back on its own; `timeout`, `aborted`).
     */
    whenUp(connectionKey: string | undefined, opts: { signal?: AbortSignal; timeoutMs?: number } = {}): Promise<HostWait> {
      if (!connectionKey) return Promise.resolve('up');
      const e = entry(connectionKey);
      if (e.phase === 'up') return Promise.resolve('up');
      if (e.phase === 'failed') return Promise.resolve('failed');
      if (opts.signal?.aborted) return Promise.resolve('aborted');
      return new Promise<HostWait>((resolve) => {
        let timer: ReturnType<typeof setTimeout> | null = null;
        let finished = false;
        const onAbort = () => done('aborted');
        const arm = () => {
          if (timer) clearTimeout(timer);
          timer = setTimeout(() => done('timeout'), opts.timeoutMs ?? HOST_WAIT_CAP_MS);
        };
        const waiter: Waiter = { resolve: (o) => done(o), heard: arm };
        function done(outcome: HostWait) {
          if (finished) return;
          finished = true;
          e.waiters.delete(waiter);
          if (timer) clearTimeout(timer);
          opts.signal?.removeEventListener('abort', onAbort);
          resolve(outcome);
        }
        e.waiters.add(waiter);
        arm();
        opts.signal?.addEventListener('abort', onAbort, { once: true });
        if (e.phase === 'disconnected') armGone(e);
      });
    },

    /**
     * Runs one recovery against a host: waits for it to be up, then for one of its
     * {@link MAX_CONCURRENT_PER_HOST} slots. Returns how the wait ended; `fn` ran only for `up`.
     * A host that drops again while this is queued is waited for again before `fn` starts.
     */
    run(
      connectionKey: string | undefined,
      fn: () => Promise<unknown> | unknown,
      opts: { signal?: AbortSignal } = {}
    ): Promise<HostWait> {
      if (!connectionKey) return (async () => { await fn(); return 'up' as const; })();
      const e = entry(connectionKey);
      // A host that is up with a slot free starts the work NOW, in the caller's tick: the gate
      // costs nothing when there is no contention, and the order of requests a caller sends
      // in one pass is the order the host receives them.
      if (e.phase === 'up' && e.active < MAX_CONCURRENT_PER_HOST && e.queue.length === 0 && !opts.signal?.aborted) {
        e.active++;
        return execute(e, fn);
      }
      return (async (): Promise<HostWait> => {
        for (;;) {
          const wait = await store.whenUp(connectionKey, { signal: opts.signal });
          if (wait !== 'up') return wait;
          await new Promise<void>((resolve) => { e.queue.push(resolve); pump(e); });
          // Admitted. The host may have dropped while this sat in the queue, or the caller gave up.
          if (opts.signal?.aborted) { e.active--; pump(e); return 'aborted'; }
          if (e.phase !== 'up') { e.active--; pump(e); continue; }
          return execute(e, fn);
        }
      })();
    },

    /**
     * Counts one session as being brought back on this host until the returned release is
     * called. Releasing twice is harmless.
     */
    track(connectionKey: string | undefined): () => void {
      if (!connectionKey) return () => {};
      recovering = { ...recovering, [connectionKey]: (recovering[connectionKey] ?? 0) + 1 };
      let released = false;
      return () => {
        if (released) return;
        released = true;
        const n = (recovering[connectionKey] ?? 1) - 1;
        const next = { ...recovering };
        if (n <= 0) delete next[connectionKey];
        else next[connectionKey] = n;
        recovering = next;
      };
    },

    /** Sessions on this host still being brought back. */
    recoveringOn(connectionKey: string): number {
      return recovering[connectionKey] ?? 0;
    },

    /** Every host with recoveries in flight. */
    get recovering(): Readonly<Record<string, number>> {
      return recovering;
    },

    /** Subscribes to the backend's per-host state. Returns the unsubscribe. */
    init(deps: { lookupManager: (id: string) => ManagerFacts | undefined }): () => void {
      lookupManager = deps.lookupManager;
      const offState = on<{ connectionKey: string; state: string }>('connection:stateChanged', (p) => {
        store.observe(p.connectionKey, p.state);
      });
      // A new backend process knows nothing this page recorded about its hosts, and may never
      // report a host it has not connected yet. Holding a waiter on the old backend's last word
      // ("reconnecting") would park every recovery for the cap, so what was known is forgotten
      // and every host counts as up until the new backend says otherwise.
      const offSocket = onConnectionChange((change) => {
        if (change.status !== 'connected' || !change.reconnected) return;
        for (const e of hosts.values()) {
          e.phase = 'up';
          clearGone(e);
          settle(e, 'up');
        }
      });
      return () => { offState(); offSocket(); lookupManager = () => undefined; };
    },

    /** Test seam. */
    reset() {
      for (const e of hosts.values()) { clearGone(e); settle(e, 'aborted'); }
      hosts.clear();
      recovering = {};
    }
  };
  return store;
}

export const hostRecovery = createHostRecovery();
