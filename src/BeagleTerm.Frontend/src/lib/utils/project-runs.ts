/**
 * A project's runs as info lines (spec v11 §6.6): the builds, tests, lints and CI jobs the window
 * already knows of, shaped to one line each and bounded per project. Pure.
 *
 * The lines come from registered sources (`stores/run-line-sources.svelte.ts`): the check runs the
 * daemon recognised (`utils/check-run-lines.ts`) is one, and features outside core register their own.
 * Each line carries its own `open()`, so nothing here or in the lens knows what a source is.
 *
 * Which project a run belongs to is decided in `buildProjects` (the lens's one grouping); which of a
 * project's runs are shown is decided here.
 */

export type RunLineKind = 'build' | 'test' | 'lint' | 'ci';
export type RunLineState = 'running' | 'waiting' | 'passed' | 'failed' | 'cancelled' | 'cut-off';

export interface RunLine {
  /** Unique across sources: `<source>:<id>`. */
  id: string;
  /** The registered source's id; part of the series a run supersedes within. */
  source: string;
  kind: RunLineKind;
  name: string;
  state: RunLineState;
  /** "2 failed · 10 passed", "waiting", "on buildhost3". */
  detail: string;
  /**
   * The source's daemon said the machinery failed (an infra failure, a cancel by the system): the line is red.
   * A `failed` line without it is a verdict — failing tests to read, shown as a finding, never as an error.
   */
  alerts?: boolean;
  /** Epoch ms. */
  startedAt: number;
  endedAt?: number;
  /** The project key its path resolved to, when it has a path. */
  projectKey?: string;
  /** The repository's name, when that is all a source can say. */
  repoName?: string;
  /** The row menu's item for `open`: "Open checks". */
  openLabel: string;
  /** The end of the row's accessible name: "opens its checks" (read as "Enter opens its checks."). */
  openHint: string;
  /** Whether opening it brings work forward (the lens then hands focus to the work area). */
  opensWork?: boolean;
  /** Opens the run's own view. */
  open(): void;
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

/** A time off the wire as epoch ms: an ISO string, epoch seconds or epoch ms. */
export function epochMs(t: string | number | null | undefined): number | undefined {
  if (t === null || t === undefined || t === '') return undefined;
  if (typeof t === 'number') return t < 1e12 ? t * 1000 : t;
  const v = Date.parse(t);
  return Number.isNaN(v) ? undefined : v;
}
