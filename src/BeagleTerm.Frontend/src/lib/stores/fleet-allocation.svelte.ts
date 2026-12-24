/**
 * The fleet's allocation, mirrored from the local daemon (contract: fleet allocation, window part).
 *
 * The daemon beside the window aggregates every machine's tman queues, leases and agents into one
 * `FleetSnapshot`; this store holds the latest one and nothing else. It asks once when the first
 * viewer starts (`fleet:allocation`), then takes the daemon's pushes (`fleet:allocationChanged`): the
 * steps since the push before (`fleet-steps.ts`), or a whole snapshot. A push or reply whose `rev` is not newer than
 * the one held is dropped — a reply that was in flight while a push landed must not roll the view back —
 * unless it comes from a different daemon instance, whose revisions start over. Steps that start after the revision
 * held mean a push was missed: it asks, naming the revision it holds, and is answered with the steps it lacks or the whole.
 *
 * The acts it offers are the user's: Cancel (`fleet:cancel`, `force: "user"`, after the page asked;
 * a lease goes through the lease table's own release), Reserve and Unreserve. Each hands back the
 * daemon's refusal as text. Nothing here decides what is allowed — the daemon refuses, the panel
 * shows the refusal.
 */
import { flushSync, untrack } from 'svelte';
import { tryRequest } from './rpc';
import { pageUse, whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';
import { on } from './messages';
import { fleetLeaseStore } from './fleet-leases.svelte';
import {
  FLEET_OVERUSE_OWNER, type FleetAgent, type FleetAllocation, type FleetAllocationChanged, type FleetHost, type FleetMachine,
  type FleetQueueChange, type FleetReserveParams, type FleetSnapshot, type FleetSteps
} from '$lib/types/fleet';
import { toMs } from '$lib/utils/fleet-view';
import { isFleetSteps, takeSteps } from '$lib/components/fleet/fleet-steps';
import { registerReviewHome } from '$lib/utils/review-homes';
import { pinnedHosts, type PinnedHostSpec } from './pinned-hosts.svelte';

/** A safety net under the pushes, while the window is visible. */
export const FLEET_ALLOCATION_POLL_MS = 30_000;

function isSnapshot(v: unknown): v is FleetSnapshot {
  const s = v as FleetSnapshot | null;
  return !!s && typeof s === 'object' && typeof s.rev === 'number' && typeof s.instanceId === 'string'
    && Array.isArray(s.machines);
}

/** The entries that are objects, one per key: a keyed list throws on a duplicate, and one bad entry must not blank the panel. */
function entries<T>(list: unknown, key: (e: T) => string | undefined): T[] {
  const seen = new Set<string>();
  return (Array.isArray(list) ? (list as T[]) : []).filter((e) => {
    const k = e && typeof e === 'object' ? key(e) : undefined;
    if (!k || seen.has(k)) return false;
    seen.add(k);
    return true;
  });
}

/** Missing arrays become empty ones, entries without an identity are left out, so the views never guard each field. */
function normalize(s: FleetSnapshot): FleetSnapshot {
  return {
    ...s,
    machines: entries<FleetMachine>(s.machines, (m) => m.name),
    allocations: entries<FleetAllocation>(s.allocations, (a) => (a.id && a.machine ? `${a.machine}/${a.id}` : undefined)),
    agents: entries<FleetAgent>(s.agents, (a) => a.id),
    hosts: entries<FleetHost>(s.hosts, (h) => h.name)
  };
}

/**
 * The held snapshot with a same-`rev` answer's clock: the daemon's `rev` leaves the poll and reading times out, so on a quiet fleet
 * only these say it was read again ("as of 10s ago", not "as of 3h ago"). Every other part keeps its identity, so
 * nothing drawn from it is worked out again.
 */
function reread(held: FleetSnapshot, next: FleetSnapshot): FleetSnapshot {
  const polled = new Map(next.machines.filter((m) => !!m).map((m) => [m.name, m.polledAt]));
  return { ...held, at: next.at, usage: next.usage ?? held.usage, machines: held.machines.map((m) => ({ ...m, polledAt: polled.get(m.name) ?? m.polledAt })) };
}

function createFleetAllocationStore() {
  // Raw: it is only ever replaced, part by part, and what a step leaves alone keeps its identity.
  let snapshot = $state.raw<FleetSnapshot | null>(null);
  /** Why the last ask failed, while there is no snapshot to show instead. */
  let error = $state<string | null>(null);
  let loading = $state(false);
  /** Since when the daemon has not answered, while a snapshot it gave earlier is on show; null while it answers. */
  let unanswered = $state<{ since: number; error: string } | null>(null);
  let viewers = 0;
  /** Viewers that have the fleet open, not only its lines: the daemon asks the machines as often as someone looks. */
  let watchers = 0;
  /** Whether a viewer holds the store fed: the snapshot is current, not the last one seen. Reactive. */
  let live = $state(false);
  let stopPoll: (() => void) | undefined;
  let stopEvents: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;
  /** A push told of a revision this page could not step to, since the last ask went out. */
  let missed: { instanceId: string; rev: number } | null = null;

  /**
   * Takes a snapshot if it is newer than the one held: a higher `rev` from the same daemon
   * instance, or any `rev` from a new one (a restarted daemon counts again from the start).
   * Returns whether it was taken.
   */
  function apply(next: FleetSnapshot): boolean {
    if (!isSnapshot(next)) return false;
    const held = snapshot;
    if (held && held.instanceId === next.instanceId && next.rev <= held.rev) {
      if (next.rev === held.rev && toMs(next.at) !== undefined && toMs(next.at)! > (toMs(held.at) ?? 0)) snapshot = reread(held, next);
      return false;
    }
    snapshot = normalize(next);
    error = null;
    flushSync();
    return true;
  }

  /** Takes the steps when they start at or before the revision held; notes what was missed when they do not. */
  function applySteps(s: FleetSteps): void {
    const next = takeSteps(snapshot, s);
    if (next === 'missed') {
      missed = { instanceId: s.instanceId, rev: s.rev };
    } else if (next !== snapshot) {
      snapshot = normalize(next);
      error = null;
      flushSync();
    }
  }

  /**
   * Whether an ask is someone looking, for whom the daemon then reads every machine more often. Lines in a window nobody
   * has touched for a while still ask, so that a daemon that stopped answering shows, but count for nobody.
   */
  const looking = () => watchers > 0 || pageUse.inUse();

  /** Whether the snapshot still lacks what a push told of. */
  const behind = () => !!missed && !(snapshot?.instanceId === missed.instanceId && snapshot.rev >= missed.rev);

  async function refreshNow() {
    // An answer already on its way when a push told of something newer may have been made before it: ask again.
    // So is one made for nobody when someone has come to look since: the daemon is told of them at once.
    let counted: boolean;
    do {
      missed = null;
      counted = looking();
      if (!await askOnce()) return;
    } while (behind() || (!counted && looking()));
  }

  /** Asks for the snapshot, or the steps after the one held. False when the daemon could not be asked. */
  async function askOnce(): Promise<boolean> {
    loading = true;
    const outcome = await tryRequest<FleetSnapshot | FleetSteps | { snapshot: FleetSnapshot }>(
      'fleet:allocation', { watching: watchers > 0, ...(!looking() && { looking: false }), ...(snapshot && { since: snapshot.rev, instanceId: snapshot.instanceId }) });
    loading = false;
    if (!outcome.ok) {
      // Could not ask is not "nothing booked": keep the last snapshot, and say why only without one.
      if (!snapshot) error = outcome.error.message;
      else unanswered = { since: unanswered?.since ?? Date.now(), error: outcome.error.message };
      flushSync();
      return false;
    }
    unanswered = null;
    if (isFleetSteps(outcome.value)) {
      applySteps(outcome.value);
    } else {
      const value = outcome.value as FleetSnapshot & { snapshot?: FleetSnapshot };
      apply(value.snapshot ?? value);
    }
    flushSync();
    return true;
  }

  function refresh(): Promise<void> {
    // Untracked: a viewer starts this in an effect of its own, which a new snapshot must not start again.
    inFlight ??= untrack(refreshNow).finally(() => { inFlight = null; });
    return inFlight;
  }

  function onVisible() {
    if (pageVisibility.isVisible()) void refresh();
  }

  /**
   * Keeps the snapshot current until the returned stop is called. `watching`: the caller is the fleet itself, open in front of the user;
   * a line or a list that shows a part of it in passing leaves it out, and other machines are then asked less often.
   */
  function start({ watching = false }: { watching?: boolean } = {}): () => void {
    const opened = watching && watchers++ === 0;
    // Said at once; a read already on its way said otherwise, so it is followed by another.
    if (opened && viewers > 0) void (inFlight ? inFlight.then(() => refresh()) : refresh());
    if (viewers++ === 0) {
      live = true;
      stopEvents = on<FleetAllocationChanged | FleetSteps>('fleet:allocationChanged', (p) => {
        unanswered = null;   // a push is the daemon answering
        if (isFleetSteps(p)) {
          applySteps(p);
          if (behind()) void refresh();
          return;
        }
        const next = p?.snapshot;
        if (!next) return;
        // The envelope's rev is the push's; the snapshot carries the same one.
        apply(typeof next.rev === 'number' ? next : { ...next, rev: p.rev });
      });
      void refresh();
      stopPoll = whileInUse(onVisible, FLEET_ALLOCATION_POLL_MS);
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      if (watching) watchers--;
      if (--viewers === 0) {
        live = false;
        stopPoll?.();
        stopPoll = undefined;
        stopEvents?.();
        stopEvents = undefined;
      }
    };
  }

  /**
   * Ends a run as the user. The caller has already asked them. A lease is the lease table's, and
   * ends through its release; everything else is `fleet:cancel` on the machine that runs it.
   * Returns the daemon's refusal, or null.
   */
  async function cancel(a: FleetAllocation): Promise<string | null> {
    if (a.source === 'lease') return fleetLeaseStore.release(a.id);
    const outcome = await tryRequest('fleet:cancel', { machine: a.machine, allocationId: a.id, force: 'user' });
    if (!outcome.ok) return outcome.error.message;
    void refresh();
    return null;
  }

  /** Books a hold. Returns the allocation the daemon made, or its refusal. */
  async function reserve(params: FleetReserveParams): Promise<{ allocation: FleetAllocation | null; error: string | null }> {
    const payload: Record<string, unknown> = { ...params };
    for (const k of Object.keys(payload)) if (payload[k] === undefined) delete payload[k];
    const outcome = await tryRequest<{ allocation?: FleetAllocation }>('fleet:reserve', payload, {
      // A waiting reserve stays open until admitted; the daemon's heartbeat keeps it alive.
      timeoutMs: params.wait ? 60_000 : undefined
    });
    if (!outcome.ok) return { allocation: null, error: outcome.error.message };
    void refresh();
    return { allocation: outcome.value?.allocation ?? null, error: null };
  }

  /**
   * Starts a waiting run now, as the user (the caller explained and asked first). tman checks the room the machine really
   * has and its pressure guard; `waitingOn` is what the run still waits on, when the daemon knew; `unproven` says why
   * the request did not count as the user's own, so the queue may still hold the run back. Returns the refusal, or null.
   */
  async function startNow(a: FleetAllocation, reason?: string): Promise<{ error: string | null; waitingOn: string | null; unproven: string | null }> {
    const payload: Record<string, unknown> = { machine: a.machine, allocationId: a.id };
    if (reason) payload.reason = reason;
    const outcome = await tryRequest<{ changed?: FleetQueueChange[]; waitingOn?: string | null; unproven?: string | null }>('fleet:startNow', payload);
    if (!outcome.ok) return { error: outcome.error.message, waitingOn: null, unproven: null };
    void refresh();
    return { error: null, waitingOn: outcome.value?.waitingOn ?? null, unproven: outcome.value?.unproven ?? null };
  }

  /** Sets one waiting run's priority (-9..9) as the user. Returns the daemon's refusal, or null. */
  async function setPriority(a: FleetAllocation, priority: number): Promise<string | null> {
    const outcome = await tryRequest('fleet:prio', { machine: a.machine, allocationId: a.id, priority });
    if (!outcome.ok) return outcome.error.message;
    void refresh();
    return null;
  }

  /**
   * Sets a project's priority as the user: every waiting run of it on every machine, and — `future`, when the daemon could
   * reach fleet-run on the hub — its runs from now on.
   */
  async function setProjectPriority(repo: string, priority: number): Promise<{ error: string | null; future: boolean }> {
    const outcome = await tryRequest<{ future?: boolean }>('fleet:prio', { repo, priority });
    if (!outcome.ok) return { error: outcome.error.message, future: false };
    void refresh();
    return { error: null, future: outcome.value?.future === true };
  }

  async function unreserve(allocationId: string): Promise<string | null> {
    const outcome = await tryRequest('fleet:unreserve', { allocationId });
    if (!outcome.ok) return outcome.error.message;
    void refresh();
    return null;
  }

  return {
    get snapshot(): FleetSnapshot | null { return snapshot; },
    get error(): string | null { return error; },
    get loading(): boolean { return loading; },
    /**
     * Set while the daemon does not answer and the snapshot is the last it gave: every state and figure in it is then as old as
     * that, however "ok" it says a machine is. Whoever draws the snapshot says so.
     */
    get unanswered(): { since: number; error: string } | null { return unanswered; },
    /** Whether a viewer holds it fed (pushes and polls): what the snapshot says is current. */
    get live(): boolean { return live; },
    /** Whether the daemon has answered at all: an older one has no `fleet.allocation`. */
    get available(): boolean { return snapshot !== null; },
    start,
    refresh,
    apply,
    cancel,
    reserve,
    unreserve,
    startNow,
    setPriority,
    setProjectPriority,
    /** Test reset. */
    reset() {
      snapshot = null;
      missed = null;
      error = null;
      unanswered = null;
      loading = false;
    }
  };
}

export const fleetAllocationStore = createFleetAllocationStore();

/**
 * Whether the Fleet panel is open. One flag in one place, like `settingsDialog`, so the dock entry
 * and the go-to overlay's "Fleet" command open the same panel.
 */
let panelOpen = $state(false);
/** The host the panel was opened at (a dock line), for it to bring into view; null for the whole fleet. */
let panelHost = $state<string | null>(null);
/** Opened at the queue (a queue notice's "open the queue"), and the project to bring into view there; null for none. */
let panelQueue = $state(false);
let panelProject = $state<string | null>(null);

export const fleetPanel = {
  get isOpen() { return panelOpen; },
  get host() { return panelHost; },
  get queue() { return panelQueue; },
  get project() { return panelProject; },
  open(host?: string) { panelHost = host ?? null; panelQueue = false; panelProject = null; panelOpen = true; },
  /** Opens the panel at its queue view, at a project when one is named (a project with work waiting on `host`). */
  openQueue(host?: string | null, project?: string | null) {
    panelHost = host ?? null;
    panelQueue = true;
    panelProject = project ?? null;
    panelOpen = true;
  },
  close() { panelOpen = false; panelHost = null; panelQueue = false; panelProject = null; },
  toggle() { panelOpen = !panelOpen; if (!panelOpen) { panelHost = null; panelQueue = false; panelProject = null; } }
};

// The over-use question for a run no terminal here started is owned by the Fleet panel: the Inbox opens it there.
registerReviewHome(FLEET_OVERUSE_OWNER, () => fleetPanel.open());

/**
 * The inventory's machines, as hosts the rail always lists (the generic pinned-hosts seam): each one
 * the inventory gives an ssh destination, in inventory order, by the machine's own name. A Windows
 * surface is left out (a window reaches a session server on Linux and macOS hosts), and so is one
 * with no ssh destination (a WSL distro, a machine marked unreachable). This computer is the rail's
 * own local row; the seam drops a host that resolves to it.
 */
export function inventoryHosts(snapshot: FleetSnapshot | null): PinnedHostSpec[] {
  return (snapshot?.machines ?? [])
    .filter((m) => typeof m.ssh === 'string' && m.ssh.length > 0 && m.os !== 'windows')
    .map((m) => ({ uri: `workspace://${m.ssh}`, label: m.name }));
}

pinnedHosts.register('inventory', () => inventoryHosts(fleetAllocationStore.snapshot), {
  start: () => fleetAllocationStore.start()
});

// The state review's queue notices (false bottleneck, shortage) get their one-click acts in the post card: registered
// from fleet's own code with core's generic post-extras seam. Loaded apart, as the relay below.
if (typeof window !== 'undefined' && import.meta.env.MODE !== 'test') {
  void import('$lib/components/fleet/fleet-queue-notices').then((m) => m.registerQueueNoticeExtra()).catch(() => {});
}

// Each terminal's fleet runs, handed to its daemon for its why-line while this store is fed (fleet-waits-relay).
// Loaded apart: the relay reads this store, and the store must not wait on it.
if (typeof window !== 'undefined' && import.meta.env.MODE !== 'test') {
  void import('$lib/components/fleet/fleet-waits-relay.svelte').then((m) => m.startWaitsRelay()).catch(() => {});
}
