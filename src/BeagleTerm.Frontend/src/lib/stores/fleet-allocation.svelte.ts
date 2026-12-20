/**
 * The fleet's allocation, mirrored from the local daemon (contract: fleet allocation, window part).
 *
 * The daemon beside the window aggregates every machine's tman queues, leases and agents into one
 * `FleetSnapshot`; this store holds the latest one and nothing else. It asks once when the first
 * viewer starts (`fleet:allocation`), then takes the daemon's pushes (`fleet:allocationChanged
 * {rev, snapshot}`, full snapshots). A push or reply whose `rev` is not newer than the one held is
 * dropped — a reply that was in flight while a push landed must not roll the view back — unless it
 * comes from a different daemon instance, whose revisions start over.
 *
 * The acts it offers are the user's: Cancel (`fleet:cancel`, `force: "user"`, after the page asked;
 * a lease goes through the lease table's own release), Reserve and Unreserve. Each hands back the
 * daemon's refusal as text. Nothing here decides what is allowed — the daemon refuses, the panel
 * shows the refusal.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { pageVisibility, whileVisible } from './page-visibility.svelte';
import { on } from './messages';
import { fleetLeaseStore } from './fleet-leases.svelte';
import { FLEET_OVERUSE_OWNER, type FleetAllocation, type FleetAllocationChanged, type FleetReserveParams, type FleetSnapshot } from '$lib/types/fleet';
import { registerReviewHome } from '$lib/utils/review-homes';
import { pinnedHosts, type PinnedHostSpec } from './pinned-hosts.svelte';

/** A safety net under the pushes, while the window is visible. */
export const FLEET_ALLOCATION_POLL_MS = 30_000;

function isSnapshot(v: unknown): v is FleetSnapshot {
  const s = v as FleetSnapshot | null;
  return !!s && typeof s === 'object' && typeof s.rev === 'number' && typeof s.instanceId === 'string'
    && Array.isArray(s.machines);
}

/** Missing arrays become empty ones, so the views never guard each field. */
function normalize(s: FleetSnapshot): FleetSnapshot {
  return {
    ...s,
    machines: s.machines ?? [],
    allocations: Array.isArray(s.allocations) ? s.allocations : [],
    agents: Array.isArray(s.agents) ? s.agents : [],
    hosts: Array.isArray(s.hosts) ? s.hosts : []
  };
}

function createFleetAllocationStore() {
  let snapshot = $state<FleetSnapshot | null>(null);
  /** Why the last ask failed, while there is no snapshot to show instead. */
  let error = $state<string | null>(null);
  let loading = $state(false);
  let viewers = 0;
  /** Whether a viewer holds the store fed: the snapshot is current, not the last one seen. Reactive. */
  let live = $state(false);
  let stopPoll: (() => void) | undefined;
  let stopEvents: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;

  /**
   * Takes a snapshot if it is newer than the one held: a higher `rev` from the same daemon
   * instance, or any `rev` from a new one (a restarted daemon counts again from the start).
   * Returns whether it was taken.
   */
  function apply(next: FleetSnapshot): boolean {
    if (!isSnapshot(next)) return false;
    const held = snapshot;
    if (held && held.instanceId === next.instanceId && next.rev <= held.rev) return false;
    snapshot = normalize(next);
    error = null;
    flushSync();
    return true;
  }

  async function refreshNow() {
    loading = true;
    const outcome = await tryRequest<FleetSnapshot | { snapshot: FleetSnapshot }>('fleet:allocation', {});
    loading = false;
    if (!outcome.ok) {
      // Could not ask is not "nothing booked": keep the last snapshot, and say why only without one.
      if (!snapshot) error = outcome.error.message;
      flushSync();
      return;
    }
    const value = outcome.value as FleetSnapshot & { snapshot?: FleetSnapshot };
    if (!apply(value.snapshot ?? value)) flushSync();
  }

  function refresh(): Promise<void> {
    inFlight ??= refreshNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  function onVisible() {
    if (pageVisibility.isVisible()) void refresh();
  }

  function start(): () => void {
    if (viewers++ === 0) {
      live = true;
      stopEvents = on<FleetAllocationChanged>('fleet:allocationChanged', (p) => {
        const next = p?.snapshot;
        if (!next) return;
        // The envelope's rev is the push's; the snapshot carries the same one.
        apply(typeof next.rev === 'number' ? next : { ...next, rev: p.rev });
      });
      void refresh();
      stopPoll = whileVisible(onVisible, FLEET_ALLOCATION_POLL_MS);
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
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
    /** Test reset. */
    reset() {
      snapshot = null;
      error = null;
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

export const fleetPanel = {
  get isOpen() { return panelOpen; },
  get host() { return panelHost; },
  open(host?: string) { panelHost = host ?? null; panelOpen = true; },
  close() { panelOpen = false; panelHost = null; },
  toggle() { panelOpen = !panelOpen; if (!panelOpen) panelHost = null; }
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

// Each terminal's fleet runs, handed to its daemon for its why-line while this store is fed (fleet-waits-relay).
// Loaded apart: the relay reads this store, and the store must not wait on it.
if (typeof window !== 'undefined' && import.meta.env.MODE !== 'test') {
  void import('$lib/components/fleet/fleet-waits-relay.svelte').then((m) => m.startWaitsRelay()).catch(() => {});
}
