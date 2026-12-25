/**
 * The Fleet panel's queue view, as data: every waiting tman run grouped by its project (`repo`), with what the daemon
 * says about each — how long it has waited, a false bottleneck (`bottleneck: 'false'`, tman's `measuredSince`) or a
 * real shortage, tman's predicted start and length, its priority, and whether start-now / prio are offered. It only
 * arranges and words what the snapshot carries: whether a wait is a false bottleneck, what may be started or moved and
 * whether a start is safe are the daemon's and tman's answers, never worked out here.
 *
 * Also the state review's queue notices (`state-review-false-bottleneck-<host>`, `state-review-shortage-<host>`):
 * which host one is about, and which of the snapshot's waiters it means.
 */
import type { FleetAllocation, FleetMachine, FleetSnapshot } from '$lib/types/fleet';
import { allocationActions, allocationTitle, machineHostName, offlineShort, toMs } from '$lib/utils/fleet-view';
import { AGE_NOW, formatAge } from '$lib/utils/activity-why';

/** The group of runs that name no project. */
export const NO_PROJECT = '';

export interface ProjectQueue {
  /** The project (`repo`), or NO_PROJECT. */
  repo: string;
  label: string;
  /** Whether its runs carry the project's name, which is how its priority finds them; a folder's name moves nothing. */
  named: boolean;
  /** Its waiters, highest priority first, then longest waiting. */
  runs: FleetAllocation[];
  falseBottlenecks: number;
  shortages: number;
  /** The priority most of its waiters have (what a project-wide change moves from); null when tman reports none. */
  priority: number | null;
  /** When its longest waiter joined the line. */
  oldestQueuedAt?: number;
}

/** A run that names no project: the folder it started in, called one. */
export const folderText = (name: string): string => `folder ${name}`;

/** A waiting tman run: what the queue view lists. */
export function isQueuedRun(a: FleetAllocation): boolean {
  return a.source === 'tman' && a.state === 'waiting';
}

function mode(values: number[]): number | null {
  if (values.length === 0) return null;
  const counts = new Map<number, number>();
  for (const v of values) counts.set(v, (counts.get(v) ?? 0) + 1);
  let best = values[0];
  for (const [v, n] of counts) if (n > (counts.get(best) ?? 0) || (n === counts.get(best) && v > best)) best = v;
  return best;
}

/**
 * The waiting runs by project: a project with a false bottleneck first (something can start now), then the most
 * waiters, then by name; runs with no project last.
 */
export function projectQueues(snapshot: Pick<FleetSnapshot, 'allocations'> | null): ProjectQueue[] {
  const groups = new Map<string, FleetAllocation[]>();
  for (const a of snapshot?.allocations ?? []) {
    if (!isQueuedRun(a)) continue;
    const repo = a.repo ? (a.repoIsFolder ? folderText(a.repo) : a.repo) : a.labels?.repo ?? NO_PROJECT;
    groups.set(repo, [...(groups.get(repo) ?? []), a]);
  }
  const out: ProjectQueue[] = [];
  for (const [repo, list] of groups) {
    const runs = [...list].sort((x, y) =>
      (y.priority ?? 0) - (x.priority ?? 0) || (toMs(x.queuedAt) ?? Infinity) - (toMs(y.queuedAt) ?? Infinity) || x.id.localeCompare(y.id));
    const queued = runs.map((r) => toMs(r.queuedAt)).filter((t): t is number => t !== undefined);
    out.push({
      repo,
      label: repo === NO_PROJECT ? 'No project' : repo,
      named: repo !== NO_PROJECT && !runs[0].repoIsFolder,
      runs,
      falseBottlenecks: runs.filter((r) => r.bottleneck === 'false').length,
      shortages: runs.filter((r) => r.bottleneck === 'shortage').length,
      priority: mode(runs.map((r) => r.priority).filter((p): p is number => typeof p === 'number')),
      oldestQueuedAt: queued.length ? Math.min(...queued) : undefined
    });
  }
  return out.sort((x, y) =>
    Number(x.repo === NO_PROJECT) - Number(y.repo === NO_PROJECT)
    || Number(y.falseBottlenecks > 0) - Number(x.falseBottlenecks > 0)
    || y.runs.length - x.runs.length
    || x.label.localeCompare(y.label));
}

/** How many of a project's waiters are drawn before "show all": a queue can hold hundreds. */
export const RUNS_SHOWN = 20;

/**
 * The waiters drawn while a project is not expanded: the first of the line, but every false bottleneck before any
 * other — those are the ones there is something to do about. In the line's order.
 */
export function shownRuns(runs: readonly FleetAllocation[], cap = RUNS_SHOWN): FleetAllocation[] {
  if (runs.length <= cap) return [...runs];
  const first = [...runs.filter((r) => r.bottleneck === 'false'), ...runs.filter((r) => r.bottleneck !== 'false')].slice(0, cap);
  const keep = new Set(first);
  return runs.filter((r) => keep.has(r));
}

export interface QuietMachines {
  /** Not answering, its waiters drawn from its last report: one line each, saying since when. */
  stale: Array<{ name: string; text: string; error: string | null }>;
  /** With no report to draw: named together. */
  unknown: string[];
}

/**
 * The machines whose queues the view cannot vouch for, so an empty or short queue is never read as the whole fleet's.
 * One with no tman has no queue, and one not polled yet says nothing.
 */
export function quietMachines(machines: readonly FleetMachine[], now: number): QuietMachines {
  return {
    stale: machines.filter((m) => m.state === 'stale').map((m) => {
      const at = toMs(m.polledAt);
      return {
        name: m.name, error: m.error ?? null,
        text: `${m.name} is not answering: its queue as of ${at === undefined ? 'its last report' : `${formatAge(now - at)} ago`}`
      };
    }),
    unknown: machines.filter((m) => m.state === 'unreachable').map((m) => { const o = offlineShort(m, now); return o ? `${m.name} (${o})` : m.name; })
  };
}

export interface BottleneckBadge {
  kind: 'false' | 'shortage';
  label: string;
  title: string;
}

/** The badge a waiter carries: the daemon's verdict in words, or null for one that only waits its turn. */
export function bottleneckBadge(a: FleetAllocation, now: number): BottleneckBadge | null {
  if (a.bottleneck === 'false') {
    const since = toMs(a.measuredSince);
    return {
      kind: 'false',
      label: 'False bottleneck',
      title: `It fits the room ${a.machine} really has${since !== undefined ? ` (for ${formatAge(now - since)})` : ''}, and waits only on bookings. Start it now, or let the queue catch up.`
    };
  }
  if (a.bottleneck === 'shortage') {
    return {
      kind: 'shortage',
      label: 'Short of room',
      title: `${a.machine} really lacks the room for it${a.waitReason ? ` (${a.waitReason})` : ''}: scale back other work, or lower a project's priority.`
    };
  }
  return null;
}

/** How long it has waited so far: "12m". */
export function waitedText(a: FleetAllocation, now: number): string {
  const since = toMs(a.queuedAt);
  return since === undefined ? '' : formatAge(now - since);
}

/** tman's prediction in words: "starts in ~5m · runs ~7m"; "" when it predicts nothing. */
export function predictedText(a: FleetAllocation, now: number): string {
  const parts: string[] = [];
  const start = toMs(a.estimatedStartAt);
  if (start !== undefined && start > now) {
    const left = formatAge(start - now);
    parts.push(left === AGE_NOW ? 'starts in a moment' : `starts in ~${left}`);
  }
  if (typeof a.predictedWallSeconds === 'number' && a.predictedWallSeconds > 0) parts.push(`runs ~${formatAge(a.predictedWallSeconds * 1000)}`);
  return parts.join(' · ');
}

/** "+2", "0", "-3". */
export function priorityText(p: number | null | undefined): string {
  if (typeof p !== 'number') return '0';
  return p > 0 ? `+${p}` : String(p);
}

/** The next priority one step up or down, kept to tman's -9..9; null at the end of the range. */
export function stepPriority(p: number | null | undefined, step: 1 | -1): number | null {
  const next = (typeof p === 'number' ? p : 0) + step;
  return next < -9 || next > 9 ? null : next;
}

export function canStartNow(a: FleetAllocation): boolean {
  return allocationActions(a).includes('start-now');
}

export function canReprioritize(a: FleetAllocation): boolean {
  return allocationActions(a).includes('prio');
}

/** What to say after a start-now that was taken: what the run still waits on, and that it may be held back when the request went unproven. */
export function startNowOutcome(name: string, waitingOn: string | null, unproven: string | null): string | null {
  const parts: string[] = [];
  if (waitingOn) parts.push(`still waits on ${waitingOn}`);
  if (unproven) parts.push('may go back in line behind a protected run');
  return parts.length ? `${name} ${parts.join(' and ')}.${unproven ? ` ${unproven}` : ''}` : null;
}

/** What the user is told before a start-now, so they confirm knowing what it does and does not override. */
export function startNowQuestion(runs: readonly FleetAllocation[]): string {
  const what = runs.length === 1 ? `"${allocationTitle(runs[0])}" on ${runs[0].machine}` : `${runs.length} waiting runs`;
  return `Start ${what} now?\n\nIt skips the line and the bookings, but tman still checks the memory and cores the machine really has free, `
    + `with its pressure guard and memory floor. If they do not fit yet, it keeps waiting and says what for.`;
}

/** A start-now that was asked and is not running yet: "start-now asked · waiting on memory pressure". */
export function startNowStatus(a: FleetAllocation): string {
  if (toMs(a.startNowAt) === undefined) return '';
  return a.waitingOn ? `start-now asked · waiting on ${a.waitingOn}` : 'start-now asked';
}

/** The machines' trust switches, for a read-only line: [["build-a", "observe"], …], machines with none left out. */
export function trustModes(machines: readonly FleetMachine[]): Array<[string, string]> {
  return machines.filter((m) => typeof m.trustMode === 'string' && m.trustMode).map((m) => [m.name, m.trustMode as string]);
}

/** What a trust mode means, for its tooltip. */
export function trustModeTitle(mode: string): string {
  switch (mode) {
    case 'on': return 'tman admits on the room the machine really has (measured), not only on bookings';
    case 'observe': return 'tman measures the real room and reports false bottlenecks, but still admits on bookings';
    case 'off': return 'tman admits on bookings alone and does not measure the real room';
    default: return mode;
  }
}

// --- the state review's queue notices -------------------------------------------------------------

export type QueueNoticeKind = 'false-bottleneck' | 'shortage';

export interface QueueNotice {
  kind: QueueNoticeKind;
  host: string;
}

const NOTICE_KEY = /^state-review-(false-bottleneck|shortage)-(.+)$/;

/** Which host a state-review queue notice is about, by its key; null for any other notice. */
export function queueNoticeOf(key: string | null | undefined): QueueNotice | null {
  const m = key ? NOTICE_KEY.exec(key) : null;
  return m ? { kind: m[1] as QueueNoticeKind, host: m[2] } : null;
}

/** Whether a machine is on the host a notice names (its own name, or the physical host it runs on). */
function onHost(snapshot: Pick<FleetSnapshot, 'machines'>, machine: string, host: string): boolean {
  if (machine === host) return true;
  const m = snapshot.machines.find((x) => x.name === machine);
  return !!m && machineHostName(m) === host;
}

/**
 * The waiters a notice means: for a false bottleneck, the runs on that host the daemon marks one (each can be started
 * now); for a shortage, every waiter there short of room — what lowering a project's priority would make way for.
 */
export function noticeRuns(snapshot: Pick<FleetSnapshot, 'machines' | 'allocations'> | null, notice: QueueNotice): FleetAllocation[] {
  if (!snapshot) return [];
  const want = notice.kind === 'false-bottleneck' ? 'false' : 'shortage';
  return snapshot.allocations.filter((a) => isQueuedRun(a) && a.bottleneck === want && onHost(snapshot, a.machine, notice.host));
}

/** The projects with work waiting on a host, most waiters first: where a shortage notice sends the user to deprioritize. */
export function noticeProjects(snapshot: Pick<FleetSnapshot, 'machines' | 'allocations'> | null, host: string): string[] {
  if (!snapshot) return [];
  const counts = new Map<string, number>();
  for (const a of snapshot.allocations)
    if (isQueuedRun(a) && onHost(snapshot, a.machine, host)) {
      const repo = a.repoIsFolder ? undefined : a.repo ?? a.labels?.repo;
      if (repo) counts.set(repo, (counts.get(repo) ?? 0) + 1);
    }
  return [...counts.entries()].sort((x, y) => y[1] - x[1] || x[0].localeCompare(y[0])).map(([r]) => r);
}
