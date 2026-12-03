/**
 * The fleet allocation snapshot, as the local daemon aggregates it (`fleet.allocation` /
 * `fleet.allocationChanged`). The window only draws it: which machine is booked by whom, what is
 * waiting, which agent owns what. Every decision — budgets, who may cancel what — is the daemon's
 * (and tman's); nothing here re-derives one.
 *
 * Optional fields are optional on the wire too: a remote machine that could not be polled has no
 * queues, a host with no tman has no holds, an older daemon sends no `hosts`.
 */
import type { ActivityState } from '$lib/utils/activity-state';

export type FleetKind = 'agent' | 'subagent' | 'build' | 'test' | 'review' | 'lint' | 'e2e' | 'other';
export const FLEET_KINDS: readonly FleetKind[] = ['agent', 'subagent', 'build', 'test', 'review', 'lint', 'e2e', 'other'];

/** `dev`: a working machine of the inventory that is neither hub, runner nor E2E box. */
export type FleetMachineRole = 'hub' | 'runner' | 'e2e' | 'dev' | 'wsl' | 'ssh' | 'local';
export type FleetMachineState = 'ok' | 'stale' | 'unreachable' | 'no-tman';
export type FleetAllocationState = 'waiting' | 'admitted' | 'running' | 'exited' | 'held' | 'queued';

/** Timestamps arrive as epoch milliseconds; an ISO string is accepted too (see `toMs`). */
export type FleetTime = number | string;

export interface FleetAmounts {
  cores?: number;
  memMb?: number;
  slots?: number;
}

export interface FleetQueue {
  name: string;
  /** The queue's effective budget: capacity minus the user reserve (and the peer surface's share). */
  budget: FleetAmounts;
  booked: FleetAmounts;
  free: FleetAmounts;
  /** Load no booking accounts for (the user's own processes). Machine-wide, so repeated per queue. */
  unattributed?: { cores?: number; memMb?: number };
  exclusiveHeld?: boolean;
  admittedCount?: number;
  waitingCount?: number;
}

export interface FleetMachineLease {
  resource: string;
  kind: string;
  capacity: number;
  held: string[];
  queued: string[];
}

export interface FleetWorktree {
  repo: string;
  name: string;
  idleHours: number;
  sizeBytes: number;
  live: boolean;
}

export interface FleetCapacity {
  cores?: number;
  memMb?: number;
}

export interface FleetMachine {
  name: string;
  role: FleetMachineRole | string;
  reach?: 'local' | 'ssh' | 'bridge' | string;
  state: FleetMachineState | string;
  error?: string | null;
  polledAt?: FleetTime | null;
  /**
   * The physical host this surface runs on (`hosts[].name`). The first contract draft used `host`
   * for the machine's capacity object; that shape is still accepted (see `machineCapacity`).
   */
  host?: string | FleetCapacity | null;
  /** The surface's own capacity, when the daemon sends it apart from `host`. */
  capacity?: FleetCapacity | null;
  os?: 'linux' | 'windows' | 'macos' | string;
  surface?: 'native' | 'wsl' | string;
  /** E2E boxes: the lease kind (`win-e2e`). */
  kind?: string;
  /** Runners: what fleet-run sends there first (`cpu` / `mem`). */
  fit?: string;
  /** This surface's share of its host's user reserve, absolute. The host card draws `hosts[].userReserve`. */
  userReserve?: FleetCapacity | null;
  /** The inventory's `agent-slots`: the `agents` queue's slot budget it asks tman for. */
  agentSlots?: number;
  queues?: FleetQueue[];
  leases?: FleetMachineLease[];
  worktrees?: FleetWorktree[];
}

/** One set of hardware and the tman surfaces on it (a WSL distro and the Windows beside it). */
export interface FleetHost {
  name: string;
  cores?: number;
  memMb?: number;
  /** What no queue may book: kept for the user's own interactive work. */
  userReserve?: FleetCapacity | null;
  /** Machine names, in the order the daemon gives them. */
  surfaces: string[];
}

export interface FleetOwner {
  host: string;
  processId?: string;
  name?: string;
}

export type FleetAction = 'cancel' | 'unreserve';

export interface FleetAllocation {
  id: string;
  machine: string;
  queue?: string;
  kind: FleetKind | string;
  state: FleetAllocationState | string;
  name?: string;
  /** The program's name only, never its arguments (they can carry tokens). */
  program?: string;
  labels?: Record<string, string>;
  agentSession?: string;
  agentLabel?: string;
  parent?: string;
  owner?: FleetOwner;
  cores?: number;
  memMb?: number;
  slots?: number;
  peakCores?: number;
  peakMemMb?: number;
  /** Cores the run's process tree kept busy over tman's latest sample. */
  currentCores?: number;
  /** Set while the daemon's over-use check finds the run well over its booking. */
  overuse?: FleetOveruse;
  queuedAt?: FleetTime;
  admittedAt?: FleetTime;
  position?: number;
  hold?: boolean;
  service?: boolean;
  exclusive?: boolean;
  source?: 'tman' | 'lease' | 'beagleterm' | string;
  /** The booking's id in tman, when it differs from `id` (a hold BeagleTerm supervises). */
  tmanId?: string;
  /** Why it was booked, as its booker said (a reservation's reason, a lease's). */
  reason?: string;
  /** What the window may do to it, when the daemon says. See `allocationActions`. */
  actions?: FleetAction[];
}

/** A run using well over what it booked (the daemon's `FleetOveruse`). */
export interface FleetOveruse {
  since: FleetTime;
  booked: number;
  measured: number;
  /** started | told (its agent was messaged) | asked (the user) | left | cancelling */
  stage: string;
  owner?: string;
}

/** The owner of the over-use questions no terminal carries; the Fleet panel shows them. */
export const FLEET_OVERUSE_OWNER = 'fleet-overuse';

export interface FleetAgent {
  id: string;
  host: string;
  processId?: string;
  name: string;
  tool?: string;
  activity?: ActivityState;
  agentSession?: string;
  parentId?: string;
  childIds?: string[];
  allocationIds?: string[];
}

export interface FleetSnapshot {
  rev: number;
  at?: FleetTime;
  instanceId: string;
  hosts?: FleetHost[];
  machines: FleetMachine[];
  allocations: FleetAllocation[];
  agents: FleetAgent[];
  /** Why the daemon could not read the machine inventory (it then shows only itself). */
  inventoryProblem?: string;
  /** Recent use per host and machine, for the dock's sparklines; absent from an older daemon. */
  usage?: FleetUsage;
}

export interface FleetAllocationChanged {
  rev: number;
  snapshot: FleetSnapshot;
}

export interface FleetReserveParams {
  machine: string;
  queue: string;
  kind: FleetKind;
  cores?: number;
  memMb?: number;
  slots?: number;
  reason: string;
  ttlMs?: number;
  wait?: boolean;
}

/**
 * One host's or machine's recent use: whole percents of its capacity (above 100 when over it), one per
 * minute from `FleetUsage.start`, the peak of the polls in that minute; null where no poll answered
 * (a gap: nobody was looking, or the machine was down). What is "in use" is what tman's queues booked
 * plus the load it did not start; `bookedOnly` says tman could not measure that load there (Windows).
 */
export interface FleetUsageSeries {
  name: string;
  cpu: Array<number | null>;
  mem: Array<number | null>;
  cpuNow?: number;
  memNow?: number;
  /** When the latest poll behind `cpuNow`/`memNow` answered (epoch ms). */
  nowAt?: number;
  bookedOnly?: boolean;
  /** A host some of whose surfaces are bookings only: their unbooked load is missing from the figure. */
  partial?: boolean;
}

export interface FleetUsage {
  /** Epoch ms of the first bucket. */
  start: number;
  /** Bucket width in ms. */
  step: number;
  hosts: FleetUsageSeries[];
  machines: FleetUsageSeries[];
}
