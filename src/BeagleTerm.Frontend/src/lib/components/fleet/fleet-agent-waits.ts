/**
 * Fleet runs as the facts a terminal's why-line is decided from (`process.reportWaits`, the daemon's `ActivityWhy`),
 * and as the rows of the Fleet panel's Agents list. Fleet's own code: core reads only generic waits, never fleet.
 *
 * A run belongs to the terminal that started it — its traced origin (provenance), else its owner (a run BeagleTerm
 * wrapped), else the agent the snapshot filed it under (by its Claude session). Only runs and leases count: an
 * agent's own slot is the agent itself, not something it waits on.
 */
import type { FleetAllocation, FleetSnapshot } from '$lib/types/fleet';
import { formatAge } from '$lib/utils/activity-why';

/** One wait as `process.reportWaits` carries it (ActivityWhy.Wait). */
export interface ReportedWait {
  noun: string;
  state: 'queued' | 'running' | 'held';
  where?: string;
  position?: number;
  reason?: string;
  flag?: string;
  /** Epoch ms the daemon expects a running run to end / a queued one to start (FleetEstimates); absent without history. */
  endsAt?: number;
  startsAt?: number;
  /** What the estimate rests on: "estimated from 32 earlier runs". */
  basis?: string;
}

export const RUN_NOUN = 'fleet run';
export const LEASE_NOUN = 'machine lease';
export const OVERUSE_FLAG = 'using more than it booked';
/** Read after "a machine lease is …" in the why-line. */
export const STUCK_FLAG = 'apparently stuck';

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
    ...(a.overuse ? { flag: OVERUSE_FLAG } : a.stuck ? { flag: STUCK_FLAG } : {}),
    ...(state === 'running' && typeof a.estimatedEndAt === 'number' ? { endsAt: a.estimatedEndAt } : {}),
    ...(state === 'queued' && typeof a.estimatedStartAt === 'number' ? { startsAt: a.estimatedStartAt } : {}),
    ...(basisOf(a) ? { basis: basisOf(a) } : {})
  };
}

/** What a run's estimate rests on, when it has one: its end on earlier runs of the same work, its start on the runs ahead of it. */
export function basisOf(a: FleetAllocation): string | undefined {
  if (typeof a.estimatedStartAt === 'number') return 'estimated from the runs ahead of it';
  return typeof a.estimatedEndAt === 'number' && a.predictedRuns ? `estimated from ${a.predictedRuns} earlier runs` : undefined;
}

/**
 * A run's estimate, for its row: "~6m left (usually up to 11m)", "starts in ~15m", "past its usual 11m", "usually up to 11m"; undefined with no
 * history. The daemon decided the times (FleetEstimates); this only words them at `now`.
 */
export function runEstimate(a: FleetAllocation, now: number): string | undefined {
  const usualMs = typeof a.predictedWallSeconds === 'number' && a.predictedRuns ? a.predictedWallSeconds * 1000 : undefined;
  const usual = usualMs === undefined ? undefined : formatAge(usualMs);
  if (typeof a.estimatedStartAt === 'number' && a.estimatedStartAt > now) return `starts in ~${formatAge(a.estimatedStartAt - now)}`;
  if (typeof a.estimatedEndAt === 'number' && a.estimatedEndAt > now) {
    const left = formatAge(a.estimatedEndAt - now);
    return `${left === 'now' ? 'ending' : `~${left} left`}${usual ? ` (usually up to ${usual})` : ''}`;
  }
  // No end is not proof that it is late: the end can have passed since the daemon last looked. Late is for the daemon to say.
  if (usual === undefined || a.state === 'waiting') return undefined;
  return a.pastUsual ? `past its usual ${usual}` : `usually up to ${usual}`;
}

/** "queued on build-a · #4 in line · memory full", "running on build-a": one run, for a row. */
export function runLabel(a: FleetAllocation): string {
  const w = waitOf(a);
  if (!w) return a.state;
  const parts = [`${w.state}${w.where ? ` on ${w.where}` : ''}`];
  if (w.position) parts.push(`#${w.position} in line`);
  if (w.reason) parts.push(w.reason);
  if (w.flag) parts.push(a.stuck && !a.overuse ? 'looks stuck' : w.flag);
  return parts.join(' · ');
}
