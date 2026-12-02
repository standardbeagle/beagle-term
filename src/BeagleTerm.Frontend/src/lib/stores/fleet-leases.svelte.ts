/**
 * The fleet's leases, for the dock (docs/features/fleet-leases.md).
 *
 * The lease table is the LOCAL session server's; this store only draws what `fleet:status` answers
 * and asks again when the daemon says a lease was taken, queued or ended (`fleet:changed`), and on
 * a poll while the window is visible. The one act it offers is the user's release, which the daemon
 * performs only for the window (`force: "user"`), after the page asks the user to confirm.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { on } from './messages';

export interface FleetLease {
  id: string;
  target: string;
  resource: string | null;
  kind: string | null;
  state: 'held' | 'queued';
  reason: string | null;
  holder: { host: string; processId: string; name: string | null };
  requestedAt: number;
  grantedAt: number | null;
  expiresAt: number;
  position: number;
}

interface FleetStatusReply {
  owner?: string;
  resources?: Array<{ name: string; kind: string; capacity: number; held: string[] }>;
  leases?: FleetLease[];
}

export const FLEET_POLL_MS = 15_000;

/** "claude", or "claude @ buildhost3" for another host's terminal. */
export function fleetHolderLabel(l: FleetLease): string {
  const who = l.holder.name || l.holder.processId;
  return l.holder.host && l.holder.host !== 'local' ? `${who} @ ${l.holder.host}` : who;
}

/** "4m", "1h 5m", "30s": how long it has been held, or waited. */
export function fleetAge(l: FleetLease, now: number): string {
  const since = l.grantedAt ?? l.requestedAt;
  const s = Math.max(0, Math.round((now - since) / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  return `${Math.floor(m / 60)}h ${m % 60}m`;
}

/** What the page asks before the user releases a lease: the dock and the Fleet panel say the same. */
export function leaseReleaseQuestion(l: FleetLease): string {
  const what = l.state === 'held' ? `${l.resource}` : `its place in line for ${l.target}`;
  return `Release ${what} from ${fleetHolderLabel(l)}? Whatever it is running there keeps running, but it no longer holds the machine.`;
}

function createFleetLeaseStore() {
  let leases = $state<FleetLease[]>([]);
  let polling = 0;
  let timer: ReturnType<typeof setInterval> | undefined;
  let stopEvents: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;

  async function refreshNow() {
    const outcome = await tryRequest<FleetStatusReply>('fleet:status', {});
    if (!outcome.ok) return; // keep the last answer: could not ask is not "none"
    leases = Array.isArray(outcome.value.leases) ? outcome.value.leases : [];
    flushSync();
  }

  function refresh(): Promise<void> {
    inFlight ??= refreshNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  function onVisible() {
    if (typeof document === 'undefined' || document.visibilityState === 'visible') void refresh();
  }

  /**
   * Ends a lease as the user. Returns the daemon's message when it refused, else null. The caller
   * has already asked the user.
   */
  async function release(leaseId: string): Promise<string | null> {
    const outcome = await tryRequest('fleet:release', { leaseId });
    if (!outcome.ok) return outcome.error.message;
    leases = leases.filter((l) => l.id !== leaseId);
    flushSync();
    void refresh();
    return null;
  }

  function start(): () => void {
    if (polling++ === 0) {
      void refresh();
      timer = setInterval(onVisible, FLEET_POLL_MS);
      stopEvents = on('fleet:changed', () => void refresh());
      if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisible);
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      if (--polling === 0) {
        clearInterval(timer);
        timer = undefined;
        stopEvents?.();
        stopEvents = undefined;
        if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', onVisible);
      }
    };
  }

  return {
    /** Held leases first, then the queue in order. */
    get leases(): FleetLease[] {
      return [...leases].sort((a, b) =>
        a.state !== b.state ? (a.state === 'held' ? -1 : 1) : a.state === 'queued' ? a.position - b.position : a.requestedAt - b.requestedAt);
    },
    get count(): number {
      return leases.length;
    },
    refresh,
    release,
    start,
    /** Test reset. */
    reset() {
      leases = [];
    }
  };
}

export const fleetLeaseStore = createFleetLeaseStore();
