/**
 * The dock's fleet lines: one per physical host (a Windows box and its WSL distro are one line), each
 * with its state, sparklines of what it had in use, and its agent slots and runs. Pure shaping of the
 * daemon's snapshot — the daemon measured the use, bucketed it and decided the host's share of its
 * surfaces (FleetUsage.cs); nothing here re-derives a figure.
 */
import { upTo } from '$lib/utils/formats.svelte';
import type { FleetAllocation, FleetHostRuns, FleetMachine, FleetRunGroup, FleetSnapshot, FleetUsageSeries } from '$lib/types/fleet';
import { FLEET_RUN_GROUPS } from '$lib/types/fleet';
import { ageText, groupHosts, isSilent, offlineShort, machineRunCounts, surfaceBooked, surfaceBudget, toMs } from './fleet-view';

/** A host's state: its worst surface's, so one surface down is never hidden behind one that is fine. */
export type DockHostState = 'ok' | 'stale' | 'unreachable' | 'asleep' | 'no-tman' | 'unknown';

const STATE_RANK: Record<DockHostState, number> = { unreachable: 0, stale: 1, 'no-tman': 2, unknown: 3, ok: 4, asleep: 5 };

export interface DockHostLine {
  name: string;
  state: DockHostState;
  /** Since when the surface that has been down longest does not answer, ms; null when all do, or the daemon does not say. */
  downSince: number | null;
  /** Unreachable only because it does not answer, which is normal; false where the daemon has no way to ask it. */
  silent: boolean;
  /** Each surface that is not fine, and why ("basebox-win: did not answer in time"); empty when all are. */
  problems: string[];
  surfaces: string[];
  usage: FleetUsageSeries | null;
  /**
   * Surfaces whose figure is their bookings alone (tman cannot measure load there, today Windows):
   * unbooked work on them — CI runners, browsers, a site's jobs — is NOT in the sparklines.
   */
  unmeasured: string[];
  /** The `agents` slots booked of the budget, over every surface that budgets them; null when none does. */
  agents: { used: number; budget: number } | null;
  running: number;
  waiting: number;
  /** Its builds, tests and CI right now, as the daemon summed them (FleetLiveRuns.cs); null when it has none. */
  work: FleetHostRuns | null;
  /** Those runs, one row each, for the expanded line: waiting first (longest wait first), then running. */
  runs: DockRunRow[];
  /**
   * A host with several surfaces (a WSL distro and the Windows beside it) is drawn as one line per surface,
   * joined in the gutter, instead of one line for the host: these, in the host's order. Empty for a host
   * with one surface, which keeps its single line.
   */
  sides: DockSideLine[];
  /** A side uses more than its share of the host (`hosts[].split.imbalanced`): the connector says so. */
  imbalanced: boolean;
  /** The host's combined cap in words ("12 cores · 64 GB"), for the connector's label; '' when unknown. */
  capText: string;
}

/** One surface of a host drawn as several lines: the same columns as a host line, its own figures. */
export interface DockSideLine {
  name: string;
  state: DockHostState;
  downSince: number | null;
  /** Unreachable only because it does not answer, which is normal; false where the daemon has no way to ask it. */
  silent: boolean;
  /** Why it is not fine, when it is not. */
  problem: string | null;
  usage: FleetUsageSeries | null;
  /** Its figure is its bookings alone (tman cannot measure load there): marked `*`. */
  bookedOnly: boolean;
  agents: { used: number; budget: number } | null;
  running: number;
  waiting: number;
  /** Its own builds, tests and CI, counted from its runs; null when it has none. */
  work: FleetHostRuns | null;
  /** What it measurably uses, as the host's split says: `unknown` is marked on the line, never drawn as zero. */
  measure: 'measured' | 'stale' | 'unknown' | null;
  /** Why the measure is unknown (or where it came from). */
  measureNote: string | null;
  /** Resources whose measured use is over its share ("cores", "mem"): coloured on the line. */
  over: string[];
}

/** One build, test, CI job or other run under an expanded host line. */
export interface DockRunRow {
  id: string;
  machine: string;
  /** Who it is for: a CI job's name, else its agent, else its own name. */
  label: string;
  repo: string | null;
  group: FleetRunGroup;
  state: 'running' | 'waiting';
  /** When it started waiting (a waiter) or was admitted (a runner), ms. */
  since: number | null;
  cores: number | null;
  memMb: number | null;
  /** The daemon's attention state for it: `stalled` when it has waited past the threshold. */
  attention: 'stalled' | null;
}

/** The rows of one host's runs, from the allocations the daemon marked with a group. */
export function dockRunRows(snapshot: FleetSnapshot, surfaces: readonly string[]): DockRunRow[] {
  const on = new Set(surfaces);
  const rows: DockRunRow[] = [];
  for (const a of snapshot.allocations) {
    if (!a.group || !on.has(a.machine)) continue;
    const waiting = a.state === 'waiting';
    rows.push({
      id: a.id,
      machine: a.machine,
      label: runLabel(a),
      repo: a.repo ? (a.repoIsFolder ? `folder ${a.repo}` : a.repo) : null,
      group: (FLEET_RUN_GROUPS as readonly string[]).includes(a.group) ? a.group : 'other',
      state: waiting ? 'waiting' : 'running',
      since: toMs(waiting ? a.queuedAt : (a.admittedAt ?? a.queuedAt)) ?? null,
      cores: typeof a.cores === 'number' ? a.cores : null,
      memMb: typeof a.memMb === 'number' ? a.memMb : null,
      attention: a.attention === 'stalled' ? 'stalled' : null
    });
  }
  const order = (r: DockRunRow) => (r.state === 'waiting' ? 0 : 1);
  return rows.sort((x, y) => order(x) - order(y) || (x.since ?? Infinity) - (y.since ?? Infinity) || x.id.localeCompare(y.id));
}

function runLabel(a: FleetAllocation): string {
  return a.labels?.job || a.agentLabel || a.labels?.agent || a.name || a.program || a.id;
}

/** The letter each group is drawn with in the dock's work column. */
export const RUN_GROUP_LETTER: Record<FleetRunGroup, string> = { build: 'B', test: 'T', ci: 'C', other: 'O' };
const RUN_GROUP_WORD: Record<FleetRunGroup, [string, string]> = {
  build: ['build', 'builds'], test: ['test', 'tests'], ci: ['CI job', 'CI jobs'], other: ['other run', 'other runs']
};

/** The groups with something running, in order: [group, count]. */
export function runningGroups(work: FleetHostRuns | null): Array<[FleetRunGroup, number]> {
  if (!work) return [];
  return FLEET_RUN_GROUPS.filter((g) => (work.running[g] ?? 0) > 0).map((g) => [g, work.running[g]]);
}

/** Runs waiting on the host. */
export function waitingTotal(work: FleetHostRuns | null): number {
  return work ? FLEET_RUN_GROUPS.reduce((n, g) => n + (work.waiting[g] ?? 0), 0) : 0;
}

/** "2 builds, 1 CI job running; 3 waiting, the longest 12m" — the work column in words. */
export function workText(work: FleetHostRuns | null, now: number): string {
  if (!work) return 'no builds, tests or CI';
  const words = (counts: FleetHostRuns['running']) =>
    FLEET_RUN_GROUPS.filter((g) => (counts[g] ?? 0) > 0).map((g) => `${counts[g]} ${RUN_GROUP_WORD[g][counts[g] === 1 ? 0 : 1]}`);
  const running = words(work.running);
  const parts = [running.length > 0 ? `${running.join(', ')} running` : 'nothing running'];
  const waiting = waitingTotal(work);
  if (waiting > 0) {
    const longest = ageText(work.oldestWaitSince, now);
    parts.push(`${words(work.waiting).join(', ')} waiting${longest ? `, the longest ${longest}` : ''}`);
    if (work.attention === 'stalled') parts.push(`waiting longer than ${work.stalledAfterMinutes} minutes`);
  }
  return parts.join('; ');
}

/** One surface's runs as work counts, the way the daemon sums a host's (FleetLiveRuns.cs). */
function sideWork(rows: DockRunRow[], stalledAfterMinutes: number): FleetHostRuns | null {
  if (rows.length === 0) return null;
  const zero = () => Object.fromEntries(FLEET_RUN_GROUPS.map((g) => [g, 0])) as unknown as FleetHostRuns['running'];
  const work: FleetHostRuns = { running: zero(), waiting: zero(), stalledAfterMinutes };
  for (const r of rows) {
    work[r.state === 'waiting' ? 'waiting' : 'running'][r.group] += 1;
    if (r.state === 'waiting' && r.since !== null && (work.oldestWaitSince === undefined || r.since < (work.oldestWaitSince as number))) work.oldestWaitSince = r.since;
    if (r.attention === 'stalled') work.attention = 'stalled';
  }
  return work;
}

function capWords(cores: number | undefined, memMb: number | undefined): string {
  const parts: string[] = [];
  if (cores !== undefined) parts.push(`${upTo(cores, 1)} cores`);
  if (memMb !== undefined) parts.push(memMb < 1024 ? `${Math.round(memMb)} MB` : `${Math.round(memMb / 1024)} GB`);
  return parts.join(' · ');
}

function asState(s: string | undefined): DockHostState {
  return s === 'ok' || s === 'stale' || s === 'unreachable' || s === 'asleep' || s === 'no-tman' ? s : 'unknown';
}

function downLongest(surfaces: readonly FleetMachine[]): number | null {
  const since = surfaces.filter((m) => m.state === 'unreachable').map((m) => toMs(m.downSince)).filter((t): t is number => t !== undefined);
  return since.length > 0 ? Math.min(...since) : null;
}

/** A line's state in a word or two: "offline 12m" where the daemon says since when, else the state. */
export function dockStateText(line: Pick<DockHostLine, 'state' | 'downSince'>, now: number): string {
  return offlineShort(line, now) ?? line.state;
}

/** One line per host, in the Fleet panel's order (where its first surface is in the inventory). */
export function dockHostLines(snapshot: FleetSnapshot | null): DockHostLine[] {
  if (!snapshot) return [];
  const work = new Map<string, FleetHostRuns>();
  for (const h of snapshot.hosts ?? []) if (h.runs) work.set(h.name, h.runs);
  const usage = new Map<string, FleetUsageSeries>();
  // A host's own series; a machine standing alone (no host in the snapshot) answers under its own name.
  for (const m of snapshot.usage?.machines ?? []) usage.set(m.name, m);
  const bookedOnly = new Set((snapshot.usage?.machines ?? []).filter((m) => m.bookedOnly).map((m) => m.name));
  for (const h of snapshot.usage?.hosts ?? []) usage.set(h.name, h);

  const hostsByName = new Map((snapshot.hosts ?? []).map((h) => [h.name, h]));
  return groupHosts(snapshot).map((g) => {
    const split = hostsByName.get(g.name)?.split;
    const hostWork = work.get(g.name) ?? null;
    const sides: DockSideLine[] = g.surfaces.length < 2 ? [] : g.surfaces.map((m) => {
      const s = asState(m.state);
      const side = split?.sides.find((x) => x.machine === m.name);
      const c = machineRunCounts(snapshot, m.name);
      const slots = surfaceBudget(m, 'slots');
      return {
        name: m.name,
        state: s,
        downSince: s === 'unreachable' ? toMs(m.downSince) ?? null : null,
        silent: s === 'unreachable' && isSilent(m),
        problem: s === 'ok' ? null : m.error || (s === 'no-tman' ? 'tman is not installed there' : s),
        usage: usage.get(m.name) ?? null,
        bookedOnly: bookedOnly.has(m.name),
        agents: slots > 0 ? { used: surfaceBooked(m, 'slots'), budget: slots } : null,
        running: c.running,
        waiting: c.waiting,
        work: sideWork(dockRunRows(snapshot, [m.name]), hostWork?.stalledAfterMinutes ?? 30),
        measure: side ? (side.measured.state as DockSideLine['measure']) : null,
        measureNote: side ? (side.measured.reason ?? side.measured.source ?? null) : null,
        over: side?.over ?? []
      };
    });
    // A surface that is off by design says nothing of its host, unless it is all there is.
    let state: DockHostState = g.surfaces.every((m) => m.state === 'asleep') ? 'asleep' : 'ok';
    const problems: string[] = [];
    let used = 0;
    let budget = 0;
    let running = 0;
    let waiting = 0;
    for (const m of g.surfaces) {
      const s = asState(m.state);
      if (STATE_RANK[s] < STATE_RANK[state]) state = s;
      if (s !== 'ok' && s !== 'asleep') problems.push(`${m.name}: ${m.error || (s === 'no-tman' ? 'tman is not installed there' : s)}`);
      // Slots are budgeted only by the `agents` queue (the spawn gate's), so a surface's slots are its agents.
      used += surfaceBooked(m, 'slots');
      budget += surfaceBudget(m, 'slots');
      const c = machineRunCounts(snapshot, m.name);
      running += c.running;
      waiting += c.waiting;
    }
    return {
      name: g.name,
      state,
      downSince: state === 'unreachable' ? downLongest(g.surfaces) : null,
      silent: state === 'unreachable' && g.surfaces.every((m) => m.state !== 'unreachable' || isSilent(m)),
      problems,
      surfaces: g.surfaces.map((m) => m.name),
      usage: usage.get(g.name) ?? null,
      unmeasured: g.surfaces.filter((m) => bookedOnly.has(m.name)).map((m) => m.name),
      agents: budget > 0 ? { used, budget } : null,
      running,
      waiting,
      work: hostWork,
      runs: dockRunRows(snapshot, g.surfaces.map((m) => m.name)),
      sides,
      imbalanced: split?.imbalanced ?? false,
      capText: capWords(split?.cores ?? g.cores, split?.memMb ?? g.memMb)
    };
  });
}

/** "42%", or "–" when unknown. */
export function percentText(v: number | null | undefined): string {
  return typeof v === 'number' && Number.isFinite(v) ? `${Math.round(v)}%` : '–';
}

/**
 * A use figure as the line shows it. Where tman sees bookings only, no booking is no reading: "–", never a 0% that
 * reads as an idle machine.
 */
export function useText(v: number | null | undefined, bookedOnly: boolean | undefined): string {
  return bookedOnly && !Math.round(v ?? 0) ? '–' : percentText(v);
}

/** The same in words: "CPU 42%", "CPU 25% booked", "CPU not measured". */
export function useWords(what: string, v: number | null | undefined, bookedOnly: boolean | undefined): string {
  if (!bookedOnly) return `${what} ${percentText(v)}`;
  return Math.round(v ?? 0) ? `${what} ${percentText(v)} booked` : `${what} not measured`;
}

/** What a sparkline draws: a machine whose use cannot be measured has no point where nothing was booked, or it would read as idle. */
export function drawnUse(values: ReadonlyArray<number | null>, bookedOnly: boolean | undefined): ReadonlyArray<number | null> {
  return bookedOnly ? values.map((v) => (Math.round(v ?? 0) ? v : null)) : values;
}

/** Whether the line's figures leave out unbooked load somewhere on the host (marked `*`). */
export function usageIncomplete(line: DockHostLine): boolean {
  return !!line.usage && (line.usage.bookedOnly === true || line.usage.partial === true || line.unmeasured.length > 0);
}

/** The line in words: its accessible name and tooltip. */
export function dockHostLineLabel(line: DockHostLine, now: number = Date.now()): string {
  const parts = [line.name, dockStateText(line, now)];
  if (line.usage) {
    const { cpuNow, memNow, bookedOnly } = line.usage;
    parts.push(useWords('CPU', cpuNow, bookedOnly), useWords('memory', memNow, bookedOnly));
  }
  if (line.agents) parts.push(`agents ${line.agents.used} of ${line.agents.budget}`);
  parts.push(`${line.running} running`, `${line.waiting} waiting`);
  if (line.work) parts.push(`builds, tests and CI: ${workText(line.work, now)}`);
  const notes = [...line.problems];
  if (usageIncomplete(line)) {
    const where = line.unmeasured.length > 0 ? line.unmeasured.join(', ') : line.name;
    notes.push(`* ${where}: bookings only, tman cannot measure its load, so unbooked work there is not counted`);
  }
  const text = parts.join(', ');
  return notes.length > 0 ? `${text}. ${notes.join('; ')}` : text;
}

/** A side line in words: its accessible name and tooltip, with the host it shares. */
export function dockSideLineLabel(side: DockSideLine, host: DockHostLine, now: number = Date.now()): string {
  const parts = [side.name, dockStateText(side, now), `on ${host.name}${host.capText ? ` (${host.capText})` : ''}`];
  if (side.usage) {
    parts.push(useWords('CPU', side.usage.cpuNow, side.bookedOnly), useWords('memory', side.usage.memNow, side.bookedOnly));
  }
  if (side.agents) parts.push(`agents ${side.agents.used} of ${side.agents.budget}`);
  parts.push(`${side.running} running`, `${side.waiting} waiting`);
  if (side.work) parts.push(`builds, tests and CI: ${workText(side.work, now)}`);
  const notes: string[] = [];
  if (side.problem) notes.push(side.problem);
  if (side.over.length > 0) notes.push(`over its share of ${host.name} (${side.over.join(', ')})`);
  if (side.measure === 'unknown') notes.push(`measured use unknown${side.measureNote ? `: ${side.measureNote}` : ''}`);
  if (side.bookedOnly) notes.push('* bookings only, tman cannot measure its load, so unbooked work there is not counted');
  const text = parts.join(', ');
  return notes.length > 0 ? `${text}. ${notes.join('; ')}` : text;
}

// --- Sparkline geometry --------------------------------------------------------------------------

export interface SparklineGeometry {
  /** One `M…L…` run per stretch of consecutive values; a null breaks the line (a gap, honestly). */
  path: string;
  /** Values with no neighbour on either side: drawn as dots, since a lone point makes no line. */
  dots: Array<[number, number]>;
  /** The newest value's point (the end dot), wherever the last value is. */
  last: [number, number] | null;
  /** The top of the scale: 100 (percent of capacity), more when a value is over capacity. */
  max: number;
}

/**
 * The points of a sparkline `width` × `height`, inset by `pad` so a 1.5px stroke and the end dot are not
 * clipped. Values are percents; the scale is 0..100 so every line reads against capacity alike, widened
 * only when a value is over it. A value is placed at its bucket, so gaps keep their width.
 */
export function sparklineGeometry(
  values: ReadonlyArray<number | null | undefined>, width: number, height: number, pad = 1.5
): SparklineGeometry {
  const n = values.length;
  const finite = values.map((v) => (typeof v === 'number' && Number.isFinite(v) ? Math.max(0, v) : null));
  const max = Math.max(100, ...finite.filter((v): v is number => v !== null));
  if (n === 0) return { path: '', dots: [], last: null, max };
  const x = (i: number) => round(n === 1 ? width / 2 : pad + (i * (width - 2 * pad)) / (n - 1));
  const y = (v: number) => round(height - pad - (v / max) * (height - 2 * pad));

  let path = '';
  const dots: Array<[number, number]> = [];
  for (let i = 0; i < n; i++) {
    const v = finite[i];
    if (v === null) continue;
    const prev = i > 0 ? finite[i - 1] : null;
    const next = i < n - 1 ? finite[i + 1] : null;
    if (prev === null && next === null) dots.push([x(i), y(v)]);
    else path += `${prev === null ? 'M' : 'L'}${x(i)} ${y(v)}`;
  }
  let last: [number, number] | null = null;
  for (let i = n - 1; i >= 0 && last === null; i--) {
    const v = finite[i];
    if (v !== null) last = [x(i), y(v)];
  }
  return { path, dots, last, max };
}

function round(v: number): number {
  return Math.round(v * 10) / 10;
}
