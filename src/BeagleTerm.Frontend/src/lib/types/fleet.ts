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
import type { HostAlert, HostVolume } from '$lib/types/host-resources';

export type FleetKind = 'agent' | 'subagent' | 'build' | 'test' | 'review' | 'lint' | 'e2e' | 'other';
export const FLEET_KINDS: readonly FleetKind[] = ['agent', 'subagent', 'build', 'test', 'review', 'lint', 'e2e', 'other'];

/** `dev`: a working machine of the inventory that is neither hub, runner nor E2E box. */
export type FleetMachineRole = 'hub' | 'runner' | 'e2e' | 'dev' | 'wsl' | 'ssh' | 'local';
export type FleetMachineState = 'ok' | 'stale' | 'unreachable' | 'asleep' | 'no-tman';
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
  /** The part of `booked` for work that runs on the machine's other surface (a WSL queue's hold for a Windows CI job). */
  forPeer?: FleetAmounts;
  free: FleetAmounts;
  /** Load no booking accounts for (the user's own processes). Machine-wide, so repeated per queue. */
  unattributed?: { cores?: number; memMb?: number };
  exclusiveHeld?: boolean;
  admittedCount?: number;
  waitingCount?: number;
  /** Its tman's trust switch and the guard's reason it is closed (tman 0.24's `measured`); absent from an older tman. */
  measured?: FleetQueueMeasured;
}

/**
 * tman's measured view of a queue: real free room, what is in use and still to come, the margin it keeps, the trust
 * switch (`mode`: on | observe | off) and `closed` — the pressure guard's reason it admits nothing now, or null.
 */
export interface FleetQueueMeasured {
  mode?: string | null;
  closed?: string | null;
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

/** A run of a machine that does not answer, as its last report had it (FleetAwayRunWire). */
export interface FleetAwayRun {
  id: string;
  state: 'running' | 'waiting';
  kind: string;
  name?: string;
  repo?: string;
  origin?: FleetOrigin;
}

export interface FleetMachine {
  name: string;
  role: FleetMachineRole | string;
  reach?: 'local' | 'ssh' | 'bridge' | string;
  state: FleetMachineState | string;
  error?: string | null;
  /** When it was last asked (while `stale`, when the report shown was made). */
  polledAt?: FleetTime | null;
  /** While it does not answer: since when. Absent while it does, and from an older daemon. */
  downSince?: FleetTime | null;
  /** While it does not answer: when it last did; absent when it never answered this daemon. */
  answeredAt?: FleetTime | null;
  /** How far its clock is ahead of the daemon's (behind: negative); the daemon corrected its times. Absent when it is right. */
  clockAheadSeconds?: number;
  /** Why its queue has no cores to give: the machine's other surface has them. Absent when it has some. */
  noCoresWhy?: string;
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
  /** What the machine's other surface has booked for work that runs on this one. */
  fromPeer?: FleetAmounts;
  /** The inventory's ssh destination for it, when it names one: what the rail connects to. */
  ssh?: string | null;
  /**
   * The filesystem holding its home (where builds and worktrees live) with the daemon's level for it (FleetDisk.cs);
   * absent when the daemon could not read it — unknown, which is neither fine nor an alarm.
   */
  volumes?: HostVolume[] | null;
  /** True when the machine inventory says its disk is not to be read; `volumes` is then absent. */
  diskNotMeasured?: boolean | null;
  /** The daemon's verdict on it: a `disk` alert when that volume is under the floor; absent when none. */
  alerts?: HostAlert[] | null;
  /** Its tman's "trust real use" switch (on | observe | off), as its queues report it; absent from an older tman. */
  trustMode?: string | null;
  /** While it does not answer: what was started from here and ran or waited there when it last did. Absent when nothing was. */
  away?: { lastSeenAt: FleetTime; runs: FleetAwayRun[]; omitted?: number };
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
  /** Its builds, tests and CI right now, as the daemon summed them; absent when it has none. */
  runs?: FleetHostRuns;
  /** How a host with several surfaces splits its capacity between them (FleetPairs.cs); absent for one surface. */
  split?: FleetSplit;
}

/**
 * What one surface measurably uses. `unknown` carries no figures — only why, and when there ever was a
 * reading, its time (`at`) so its age can be shown. Never read an unknown as zero.
 */
export interface FleetMeasure {
  state: 'measured' | 'stale' | 'unknown';
  cores?: number;
  memMb?: number;
  at?: number;
  source?: string;
  reason?: string;
  /** The part nobody booked (services, the user's own work), when tman can tell. */
  background?: { cores: number; memMb: number };
  /** Fresh, but read from the peer-load.json the sibling writes, because its store could not be listed in time. */
  secondhand?: boolean;
  /** tman's explanation for a secondhand reading (`peer.error`). Detail, not an error. */
  detail?: string;
}

export interface FleetSide {
  machine: string;
  os: string;
  surface: string;
  state: string;
  /** This side's part of the host, 0..1. */
  share: number;
  /** (combined cap − user reserve) × share, when the cap is known. */
  shareCap?: { cores: number; memMb: number };
  booked: { cores: number; memMb: number };
  measured: FleetMeasure;
  /** What its CI runners book per job, summed, and how many there are (the inventory's ci-runner blocks). */
  ciBooked?: { cores: number; memMb: number };
  ciRunners?: number;
  /** Resources whose measured use exceeds the share. */
  over?: string[];
  /** Its tman cannot reach its sibling at all (`peer.reachable` false), so it books blind to the other side. */
  peerError?: string;
  /** Its sibling was reachable but read secondhand (peer-load.json); tman's explanation. Not an error. */
  peerNote?: string;
}

export interface FleetSplit {
  cores?: number;
  memMb?: number;
  /** Where the combined cap came from: tman's physical-host, the inventory's host-cores/host-mem, or the surfaces. */
  capSource: 'tman' | 'inventory' | 'surfaces' | string;
  userReserve?: { cores: number; memMb: number };
  sides: FleetSide[];
  /** A side uses more than its share. */
  imbalanced: boolean;
  /** The whole machine's measured use (FleetTotalWire): system-wide, or the sides summed; `partial` names what is missing. */
  total?: FleetTotal;
}

export interface FleetTotal {
  state: 'measured' | 'stale' | 'partial' | 'unknown' | string;
  cores?: number;
  memMb?: number;
  at?: number;
  source: string;
  missing?: string[];
}

export interface FleetOwner {
  host: string;
  processId?: string;
  name?: string;
}

/** `start-now` and `prio`: tman 0.24's queue controls, offered on a waiting tman run. */
export type FleetAction = 'cancel' | 'unreserve' | 'start-now' | 'prio';

/** A lease that looks stuck: since when nothing has happened, and how far its holder and the user have been asked. */
export interface FleetStuck {
  since: number;
  /** Its command's own activity is measured; false: only its machine's idleness is known. */
  measured: boolean;
  stage: 'started' | 'told' | 'replied' | 'asked' | 'left' | string;
  incident: string;
  /** How many wait for the machine. */
  waiting?: number;
  reply?: string;
  replyNote?: string;
  escalated?: 'no-agent' | 'no-reply' | 'not-killed' | 'needs-user' | string;
}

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
  /** Set while the daemon's check finds the lease held by a command that does nothing (FleetStuckLeases). */
  stuck?: FleetStuck;
  queuedAt?: FleetTime;
  admittedAt?: FleetTime;
  position?: number;
  hold?: boolean;
  service?: boolean;
  exclusive?: boolean;
  source?: 'tman' | 'lease' | 'beagleterm' | string;
  /** The booking's id in tman. It differs from `id` on a hold BeagleTerm supervises. */
  tmanId?: string;
  /** The tman run on the same machine this one runs inside: a part of that run, not another one. */
  tmanParentId?: string;
  /** Why it was booked, as its booker said (a reservation's reason, a lease's). */
  reason?: string;
  /** What the window may do to it, when the daemon says. See `allocationActions`. */
  actions?: FleetAction[];
  /**
   * When this allocation is a run (a build, test, CI job or other work — not an agent's slot, a service or a
   * lease), the group the daemon put it in; absent otherwise (FleetLiveRuns.cs).
   */
  group?: FleetRunGroup;
  /** `stalled` once a waiting run has waited past the daemon's threshold (the activity-state vocabulary). */
  attention?: 'stalled';
  /** The run's repository: its `repo` label, else its project root's last segment. */
  repo?: string;
  /** `repo` is only the folder it started in: nobody said which project it is, and a project priority does not reach it. */
  repoIsFolder?: boolean;
  /** Which terminal started it, once the daemon has traced it (docs/features/provenance.md). */
  origin?: FleetOrigin;
  /** Why a waiting run is not admitted yet, in the daemon's words ("memory full", "cores full", "behind earlier runs"). */
  waitReason?: string;
  /** How long such a run takes here, from its history (tman's prediction: p90 wall seconds), and from how many runs. */
  predictedWallSeconds?: number;
  predictedRuns?: number;
  /** When the daemon expects it to end (running) or start (waiting), from that history; absent without one. */
  estimatedEndAt?: number;
  estimatedStartAt?: number;
  /** It has been under way for longer than its usual length. */
  pastUsual?: boolean;
  /** A waiter's priority, -9..9 (`tman prio`): each step places it 5 minutes earlier or later in line. */
  priority?: number;
  /** Since when it fits the room the machine really has but waits on bookings (a false bottleneck). */
  measuredSince?: number;
  /** A start-now request: when, by whom, and the guard's reason it cannot start yet (`waitingOn`). */
  startNowAt?: number;
  startNowBy?: string;
  waitingOn?: string;
  /** tman's predicted cost of this work, from its history. */
  predictedMemMb?: number;
  predictedCores?: number;
  /** A running job: memory it may still add, and the rest of its usual peak. */
  toComeMb?: number;
  restPeakMb?: number;
  /**
   * The daemon's verdict on a waiter: `false` — a false bottleneck (it fits by measure, only bookings hold it);
   * `shortage` — the room is really not there. Absent otherwise.
   */
  bottleneck?: 'false' | 'shortage';
}

/** What `fleet:startNow` / `fleet:prio` answer: the runs tman changed, and for a project whether future runs follow. */
export interface FleetQueueChange {
  id: string;
  name?: string;
  queue?: string;
  priority?: number;
  startNowAt?: number;
  machine: string;
}

/** Where a run or hold came from: the terminal that started it and how that was found. */
export interface FleetOrigin {
  /** label | ancestry | ssh-socket | unknown */
  method: string;
  host?: string;
  processId?: string;
  /** Its tmux-style pane address (`%6`). */
  pane?: string;
  /** The agent running in it (claude, codex, …). */
  agent?: string;
  project?: string;
  /** The terminal's name. */
  name?: string;
  /** How the window reaches its host: `<hostKey>/<processId>` is a message address. */
  hostKey?: string;
}

/** A run using well over what it booked (the daemon's `FleetOveruse`): one incident. */
export interface FleetOveruse {
  since: FleetTime;
  booked: number;
  measured: number;
  /**
   * started | told (its agent was messaged) | replied (its agent answered: `reply`) | asked (escalated to the user:
   * `escalated` says why) | left | raised (its booking was raised) | watching (over its booking and harming
   * nothing: nobody is messaged) | cancelling
   */
  stage: string;
  owner?: string;
  /** The incident id the agent's reply names. */
  incident?: string;
  /** What it is over on: `cores`, `memory`. */
  reasons?: string[];
  bookedMemMb?: number;
  memMb?: number;
  /**
   * Why somebody has to step in, absent while the run harms nothing: `waiting` (other work waits because of it) |
   * `slowed` (the machine loses time) | `oom-risk` (it is running out of memory).
   */
  need?: string;
  /** `oom-risk`: the user is asked a minute after the agent was told, whatever it answered. */
  severe?: boolean;
  /** The agent's answer: killed | finishing | fixed-future | restarting | needs-user. */
  reply?: string;
  replyNote?: string;
  /** Why the user was asked: no-agent | needs-user | no-reply | not-killed | oom-risk. */
  escalated?: string;
  /** The told agent's message address on another host (`<hostKey>/<processId>`). */
  ownerAddress?: string;
  /** Nobody was messaged, because it harms nothing: its booking was `raised`, or it is being `watching`ed. */
  auto?: boolean;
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
  /** Allocations the daemon left out of the list (it is bounded); the hosts' counts hold them. Absent when it is whole. */
  allocationsOmitted?: number;
  /** Recent use per host and machine, for the dock's sparklines; absent from an older daemon. */
  usage?: FleetUsage;
}

/** What a run is shown as in the dock: the daemon's grouping of tman's kinds. */
export type FleetRunGroup = 'build' | 'test' | 'ci' | 'other';
export const FLEET_RUN_GROUPS: readonly FleetRunGroup[] = ['build', 'test', 'ci', 'other'];

export interface FleetRunCounts {
  build: number;
  test: number;
  ci: number;
  other: number;
  total: number;
}

/** A host's work right now (FleetHostRunsWire). */
export interface FleetHostRuns {
  running: FleetRunCounts;
  waiting: FleetRunCounts;
  /** When the longest waiter started waiting. */
  oldestWaitSince?: FleetTime;
  /** `stalled` when any run has waited past `stalledAfterMinutes`. */
  attention?: 'stalled';
  stalledAfterMinutes: number;
}

/** One day of a host's (or the fleet's) runs, as `fleet:stats` answers it (FleetRunStats.cs). */
export interface FleetRunDay {
  date: string;
  runs: number;
  kinds: Record<string, number>;
  failures: number;
  /** Runs that ended while still queued (moved, withdrawn, caller gone): not in `runs` nor `failures`. Absent from an older daemon. */
  cancelled?: number;
  cpuHours: number;
  wallHours: number;
  bookedCoreHours: number;
  waited: number;
  waitP50Seconds?: number;
  waitP90Seconds?: number;
  waitMaxSeconds?: number;
  capacityCores?: number;
  usedCores?: number;
  utilisation?: number;
  /**
   * Outcomes, classified by the daemon (FleetRunOutcome.cs) — absent from an older daemon. `verdicts` are failing
   * tests, lint or builds: the work's result, a success for the fleet. `fleetFaults` = `infraFailures` (by
   * `infraCauses`) + `cancelledBySystem`: the fleet's own failures. `unclassifiedFailures` are from hours recorded
   * before outcomes, which cannot be split; `failures` is the two together.
   */
  passed?: number;
  verdicts?: number;
  infraFailures?: number;
  infraCauses?: Record<string, number>;
  cancelledByOwner?: number;
  cancelledBySystem?: number;
  relocated?: number;
  unknown?: number;
  fleetFaults?: number;
  infraFailureRate?: number;
  unclassifiedRuns?: number;
  unclassifiedFailures?: number;
  /** Booked core-hours over cpu-hours, and booked over peak memory: how far bookings overstate use (1 = exact). */
  bookedOverUsedCores?: number;
  bookedOverPeakMem?: number;
  /** Of `bookedCoreHours`: work whose CPU tman could not see, in how many runs. Not in `cpuHours`, the ratios or `utilisation`. */
  unmeasuredCoreHours?: number;
  unmeasuredRuns?: number;
  /** `other` runs of hours counted while a container's standing hold was one too: up to that many of `runs` are not work. */
  otherMayBeHolds?: number;
  /** Today's runs that have not ended: in `usedCores` and `utilisation`, not in `runs` or `cpuHours`. The second: those whose CPU tman cannot see. */
  underWayRuns?: number;
  underWayUnmeasured?: number;
}

/** The whole machine's processors now, Windows and WSL together; for the fleet, the sum of the machines that count. */
export interface FleetBusy {
  state: 'measured' | 'unknown' | string;
  cores?: number;
  capacityCores?: number;
  share?: number;
  at?: number;
  /** Why it is unknown; for the fleet, which machines are missing from it. */
  reason?: string;
}

export interface FleetRunHostStats {
  host: string;
  machines: string[];
  capacityCores?: number;
  days: FleetRunDay[];
  total: FleetRunDay;
  /** Absent from an older daemon. */
  busy?: FleetBusy;
  /** Why this machine is not in the fleet's share. */
  leftOut?: string;
}

export type FleetRunTrendVerdict = 'more-efficient' | 'less-efficient' | 'mixed' | 'steady' | 'not-comparable' | 'not-enough-data';

export interface FleetRunTrend {
  verdict: FleetRunTrendVerdict | string;
  windowDays: number;
  runsPerDayBefore?: number;
  runsPerDayRecent?: number;
  cpuHoursPerDayBefore?: number;
  cpuHoursPerDayRecent?: number;
  waitP90Before?: number;
  waitP90Recent?: number;
}

export interface FleetRunCollection {
  machine: string;
  collectedAt?: number;
  attemptedAt?: number;
  error?: string;
  counted: number;
  /** The daemon's verdict: this machine's latest work may be missing from the figures. */
  behind?: boolean;
}

export interface FleetRunStats {
  days: number;
  from: string;
  to: string;
  timeZone: string;
  at: number;
  hosts: FleetRunHostStats[];
  fleet: FleetRunHostStats;
  trend: FleetRunTrend;
  collection: FleetRunCollection[];
  storedHours: number;
  retentionDays: number;
}

/** A push of the whole snapshot: what an older daemon always sends, and a newer one when the steps would weigh more. */
export interface FleetAllocationChanged {
  rev: number;
  snapshot: FleetSnapshot;
}

/** One change: the value at `p` is now `v`, is gone (`drop`), or is a keyed list whose entries now stand in `order`. */
export interface FleetStepOp {
  p: string[];
  v?: unknown;
  drop?: boolean;
  order?: string[];
}

/** What takes a reader from `base`, or any revision between, to `rev`; `clock` is the times a revision leaves out. */
export interface FleetSteps {
  instanceId: string;
  base: number;
  rev: number;
  steps: { rev: number; ops: FleetStepOp[] }[];
  clock?: {
    at?: FleetTime;
    polled?: Record<string, number>;
    usageHosts?: Record<string, number>;
    usageMachines?: Record<string, number>;
  };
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
