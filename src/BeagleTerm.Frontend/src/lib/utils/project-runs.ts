/**
 * A project's runs as info lines (spec v11 §6.6): the builds, tests, lints and CI jobs the window
 * already knows of, shaped to one line each and bounded per project. Pure.
 *
 * Sources, each the daemon's own decision passed through:
 * - check runs (`checks.svelte.ts`): what the daemon recognised in a terminal, `beaglectl op start`,
 *   or `beaglectl check report` — build/test/lint with counts;
 * - fleet runs (`fleet-allocation.svelte.ts`): tman runs and CI runner jobs the daemon grouped as
 *   build/test/ci, live only (running or waiting), naming only their repository.
 *
 * Which project a run belongs to is decided in `buildProjects` (the lens's one grouping); which of a
 * project's runs are shown is decided here.
 */
import { countsLabel, type CheckRun } from './checks';
import type { FleetAllocation, FleetTime } from '$lib/types/fleet';

export type RunLineKind = 'build' | 'test' | 'lint' | 'ci';
export type RunLineState = 'running' | 'waiting' | 'passed' | 'failed' | 'cancelled';

export interface RunLine {
  /** Unique across sources: `check:<id>`, `fleet:<id>`. */
  id: string;
  source: 'check' | 'fleet';
  kind: RunLineKind;
  name: string;
  state: RunLineState;
  /** "2 failed · 10 passed", "waiting", "running on build3". */
  detail: string;
  /** Epoch ms. */
  startedAt: number;
  endedAt?: number;
  /** The project key its path resolved to, when it has a path (checks). */
  projectKey?: string;
  /** The repository's name, when that is all it says (fleet). */
  repoName?: string;
  /** What a click opens. */
  open: { to: 'check'; run: CheckRun } | { to: 'fleet'; host: string };
}

/** Finished runs shown per project (failed ones beyond it stay until superseded). */
export const MAX_FINISHED_RUN_LINES = 3;
/** Lines shown per project in all; the rest are counted, not shown. */
export const MAX_RUN_LINES = 6;
/** A finished run that did not fail is shown for this long after it ended. */
export const PASSED_RUN_LINE_MS = 24 * 60 * 60_000;

const isLive = (l: RunLine) => l.state === 'running' || l.state === 'waiting';

/**
 * The lines one project shows, and how many more it has:
 * - every running or waiting run, newest first;
 * - of finished runs, only the newest of each series (source + kind + name) and only when nothing
 *   newer in that series has started — a newer run supersedes it, a running one included;
 * - every such FAILED run (a failure stays until superseded), then passed/cancelled ones, newest
 *   first, while the finished count is under `MAX_FINISHED_RUN_LINES` and they ended within
 *   `PASSED_RUN_LINE_MS`;
 * - at most `MAX_RUN_LINES` in all.
 */
export function selectRunLines(runs: readonly RunLine[], now: number): { lines: RunLine[]; more: number } {
  const newest = new Map<string, number>();
  for (const r of runs) {
    const s = seriesOf(r);
    newest.set(s, Math.max(newest.get(s) ?? -Infinity, r.startedAt));
  }
  const byNewest = (a: RunLine, b: RunLine) => b.startedAt - a.startedAt || a.id.localeCompare(b.id);
  const live = runs.filter(isLive).sort(byNewest);
  const seen = new Set<string>();
  const finished: RunLine[] = [];
  for (const r of runs.filter((x) => !isLive(x)).sort(byNewest)) {
    const s = seriesOf(r);
    if (seen.has(s) || r.startedAt < (newest.get(s) ?? r.startedAt)) continue;
    seen.add(s);
    finished.push(r);
  }
  const failed = finished.filter((r) => r.state === 'failed');
  const rest = finished
    .filter((r) => r.state !== 'failed' && now - (r.endedAt ?? r.startedAt) <= PASSED_RUN_LINE_MS)
    .slice(0, Math.max(0, MAX_FINISHED_RUN_LINES - failed.length));
  const all = [...live, ...failed, ...rest];
  return { lines: all.slice(0, MAX_RUN_LINES), more: Math.max(0, all.length - MAX_RUN_LINES) };
}

function seriesOf(r: RunLine): string {
  return `${r.source}\u001f${r.kind}\u001f${r.name.toLowerCase()}`;
}

function ms(t: string | FleetTime | null | undefined): number | undefined {
  if (t === null || t === undefined || t === '') return undefined;
  if (typeof t === 'number') return t < 1e12 ? t * 1000 : t;
  const v = Date.parse(t);
  return Number.isNaN(v) ? undefined : v;
}

/** A check run as a line, without its project (the store resolves that from its path). */
export function checkRunLine(run: CheckRun): RunLine | null {
  const startedAt = ms(run.startedAt);
  if (startedAt === undefined) return null;
  return {
    id: `check:${run.id}`,
    source: 'check',
    kind: run.kind,
    name: run.tool,
    state: run.state,
    detail: run.state === 'running' && !run.counts.passed && !run.counts.failed && !run.counts.errors ? 'running' : countsLabel(run),
    startedAt,
    endedAt: ms(run.endedAt ?? undefined),
    open: { to: 'check', run }
  };
}

/**
 * A fleet allocation as a line, when it is a build, test or CI run the daemon grouped (`group`) and
 * names its repository; null otherwise (an agent's slot, a service, a lease, `other` work).
 */
export function fleetRunLine(a: FleetAllocation, host: string): RunLine | null {
  if (!a.repo || (a.group !== 'build' && a.group !== 'test' && a.group !== 'ci')) return null;
  const waiting = a.state === 'waiting';
  const startedAt = ms(waiting ? a.queuedAt : (a.admittedAt ?? a.queuedAt));
  if (startedAt === undefined) return null;
  return {
    id: `fleet:${a.id}`,
    source: 'fleet',
    kind: a.group,
    name: a.name || a.program || String(a.kind),
    state: waiting ? 'waiting' : 'running',
    detail: waiting ? `waiting for ${a.machine}` : `on ${a.machine}`,
    startedAt,
    repoName: a.repo,
    open: { to: 'fleet', host }
  };
}
