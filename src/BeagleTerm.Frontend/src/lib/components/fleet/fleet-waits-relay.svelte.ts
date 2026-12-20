/**
 * Hands each terminal's daemon the fleet runs it waits on (`process:report-waits` → `process.reportWaits`), so the
 * why-line its daemon decides (`ActivityWhy`) can say "waiting on 2 fleet runs queued on build-a (memory full, #4 in
 * line)". The runs live in the daemon beside the window, the terminals often on another host, and the window is what
 * reaches both — it passes the facts; the daemon decides what they mean.
 *
 * Only while the allocation store is fed (a viewer holds it): a snapshot nobody keeps current is not reported as
 * current. Each report is a lease (`REPORT_TTL_MS`); it is renewed every `RENEW_MS` while fed, re-sent at once when the
 * snapshot changes, and a terminal that no longer waits on anything is told so with an empty list. When the store
 * stops, nothing more is sent and the daemon lets the facts lapse.
 */
import { untrack } from 'svelte';
import { tryRequest } from '$lib/stores/rpc';
import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import type { FleetSnapshot } from '$lib/types/fleet';
import { runsByTerminal, waitOf, type ReportedWait } from './fleet-agent-waits';

export const WAITS_SOURCE = 'fleet';
export const REPORT_TTL_MS = 150_000;
export const RENEW_MS = 60_000;

export interface WaitsReport {
  sessionManagerId: string;
  source: string;
  ttlMs: number;
  terminals: Array<{ processId: string; waits: ReportedWait[] }>;
}

/**
 * The reports one snapshot makes, per host (session manager): every terminal with waits, plus an empty list for each
 * terminal `previous` reported that has none now. `smOf` names the session manager a terminal's daemon lists it under.
 */
export function waitsReports(
  snapshot: FleetSnapshot | null,
  smOf: (processId: string) => string | undefined,
  previous: ReadonlyMap<string, ReadonlySet<string>>
): WaitsReport[] {
  const byHost = new Map<string, Map<string, ReportedWait[]>>();
  for (const [pid, allocations] of runsByTerminal(snapshot)) {
    const sm = smOf(pid);
    if (!sm) continue;
    const waits = allocations.map(waitOf).filter((w): w is ReportedWait => w !== null);
    if (waits.length === 0) continue;
    const host = byHost.get(sm) ?? new Map<string, ReportedWait[]>();
    host.set(pid, waits);
    byHost.set(sm, host);
  }
  for (const [sm, pids] of previous) {
    const host = byHost.get(sm) ?? new Map<string, ReportedWait[]>();
    for (const pid of pids) if (!host.has(pid)) host.set(pid, []);
    if (host.size > 0) byHost.set(sm, host);
  }
  return [...byHost].map(([sessionManagerId, terminals]) => ({
    sessionManagerId,
    source: WAITS_SOURCE,
    ttlMs: REPORT_TTL_MS,
    terminals: [...terminals].map(([processId, waits]) => ({ processId, waits }))
  }));
}

export interface WaitsRelayDeps {
  send(report: WaitsReport): void;
  setInterval?: (fn: () => void, ms: number) => unknown;
  clearInterval?: (h: unknown) => void;
}

/** The relay's state machine, apart from Svelte: `update` on every change, `stop` when the store stops. */
export function createWaitsRelay(deps: WaitsRelayDeps) {
  const every = deps.setInterval ?? ((fn: () => void, ms: number) => globalThis.setInterval(fn, ms));
  const stopEvery = deps.clearInterval ?? ((h: unknown) => globalThis.clearInterval(h as ReturnType<typeof setInterval>));
  /** Host → the terminals last reported with waits there. */
  let reported = new Map<string, Set<string>>();
  let timer: unknown = null;
  let last: { snapshot: FleetSnapshot | null; smOf: (pid: string) => string | undefined } | null = null;
  /** Host → what was last sent there: an update that changes nothing for a host sends it nothing. */
  let sent = new Map<string, string>();

  /** `renew`: the lease's renewal, sent whatever changed; otherwise only what differs from the last report. */
  function send(renew: boolean) {
    if (!last) return;
    const reports = waitsReports(last.snapshot, last.smOf, reported);
    const next = new Map<string, Set<string>>();
    const nextSent = new Map<string, string>();
    for (const r of reports) {
      const key = JSON.stringify(r.terminals);
      nextSent.set(r.sessionManagerId, key);
      if (renew || sent.get(r.sessionManagerId) !== key) deps.send(r);
      const live = new Set(r.terminals.filter((t) => t.waits.length > 0).map((t) => t.processId));
      if (live.size > 0) next.set(r.sessionManagerId, live);
    }
    reported = next;
    sent = nextSent;
  }

  return {
    update(snapshot: FleetSnapshot | null, smOf: (pid: string) => string | undefined) {
      last = { snapshot, smOf };
      send(false);
      timer ??= every(() => send(true), RENEW_MS);
    },
    stop() {
      if (timer !== null) stopEvery(timer);
      timer = null;
      last = null;
      // The daemon lets them lapse; a fresh start reports from nothing.
      reported = new Map();
      sent = new Map();
    }
  };
}

const relay = createWaitsRelay({
  send(report) {
    void tryRequest('process:report-waits', { ...report });
  }
});

let started = false;

/** Starts the relay once (fleet UI imports this when it loads). */
export function startWaitsRelay(): void {
  if (started || typeof window === 'undefined') return;
  started = true;
  $effect.root(() => {
    $effect(() => {
      const live = fleetAllocationStore.live;
      const snapshot = fleetAllocationStore.snapshot;
      // Re-run when a terminal the snapshot names becomes known to this window (its listing landed).
      processActivity.all();
      untrack(() => {
        if (!live) relay.stop();
        else relay.update(snapshot, (pid) => processActivity.sessionManagerOf(pid));
      });
    });
  });
}
