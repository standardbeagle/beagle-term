/**
 * Fleet runs as the facts a terminal's why-line is decided from (`process.reportWaits`, the daemon's `ActivityWhy`),
 * and as the rows of the Fleet panel's Agents list. Fleet's own code: core reads only generic waits, never fleet.
 *
 * A run belongs to the terminal that started it — its traced origin (provenance), else its owner (a run BeagleTerm
 * wrapped), else the agent the snapshot filed it under (by its Claude session). Only runs and leases count: an
 * agent's own slot is the agent itself, not something it waits on.
 */
import type { FleetAllocation, FleetSnapshot } from '$lib/types/fleet';

/** One wait as `process.reportWaits` carries it (ActivityWhy.Wait). */
export interface ReportedWait {
  noun: string;
  state: 'queued' | 'running' | 'held';
  where?: string;
  position?: number;
  reason?: string;
  flag?: string;
}

export const RUN_NOUN = 'fleet run';
export const LEASE_NOUN = 'machine lease';
export const OVERUSE_FLAG = 'using more than it booked';

/** Whether an allocation is something a terminal waits on: a live run or a lease. */
export function isWaitable(a: FleetAllocation): boolean {
  if (a.state === 'exited') return false;
  return a.source === 'lease' || !!a.group;
}

/** The terminal (daemon process id) each waitable allocation belongs to, by its id. */
export function runsByTerminal(snapshot: FleetSnapshot | null): Map<string, FleetAllocation[]> {
  const out = new Map<string, FleetAllocation[]>();
  if (!snapshot) return out;
  const filedUnder = new Map<string, string>();
  for (const agent of snapshot.agents ?? [])
    if (agent.processId) for (const id of agent.allocationIds ?? []) filedUnder.set(id, agent.processId);
  for (const a of snapshot.allocations ?? []) {
    if (!isWaitable(a)) continue;
    const pid = a.origin?.processId ?? a.owner?.processId ?? filedUnder.get(a.id);
    if (!pid) continue;
    const list = out.get(pid) ?? [];
    list.push(a);
    out.set(pid, list);
  }
  return out;
}

function stateOf(a: FleetAllocation): ReportedWait['state'] | null {
  switch (a.state) {
    case 'waiting':
    case 'queued':
      return 'queued';
    case 'running':
    case 'admitted':
      return 'running';
    case 'held':
      return a.source === 'lease' ? 'held' : 'running';
    default:
      return null;
  }
}

/** An allocation as the fact the daemon reads; null when its state says nothing it waits on. */
export function waitOf(a: FleetAllocation): ReportedWait | null {
  const state = stateOf(a);
  if (!state) return null;
  return {
    noun: a.source === 'lease' ? LEASE_NOUN : RUN_NOUN,
    state,
    ...(a.machine ? { where: a.machine } : {}),
    ...(state === 'queued' && typeof a.position === 'number' && a.position > 0 ? { position: a.position } : {}),
    ...(state === 'queued' && a.waitReason ? { reason: a.waitReason } : {}),
    ...(a.overuse ? { flag: OVERUSE_FLAG } : {})
  };
}

/** "queued on build-a · #4 in line · memory full", "running on build-a": one run, for a row. */
export function runLabel(a: FleetAllocation): string {
  const w = waitOf(a);
  if (!w) return a.state;
  const parts = [`${w.state}${w.where ? ` on ${w.where}` : ''}`];
  if (w.position) parts.push(`#${w.position} in line`);
  if (w.reason) parts.push(w.reason);
  if (w.flag) parts.push(w.flag);
  return parts.join(' · ');
}
