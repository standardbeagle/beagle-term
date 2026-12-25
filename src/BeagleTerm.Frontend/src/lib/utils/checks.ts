/**
 * Checks (docs/features/checks.md): build, test and lint runs the session daemon recognised in its
 * terminals. Every decision — is this a build, did it pass, which lines are diagnostics — is the
 * daemon's; this module only shapes what it sent for display. Pure, so the panel and the compact
 * summary are tested without a component.
 */
import type { ActivityState } from './activity-state';
import { CUT_OFF_WORDS, outcomeAlerts, parseRunOutcome, type RunOutcome } from './run-outcome';

export type CheckKind = 'build' | 'test' | 'lint';
/** `cut-off`: the session server went while it ran. Ended without a result, not run again, and not a failure. */
export type CheckState = 'running' | 'passed' | 'failed' | 'cancelled' | 'cut-off';

/** A state as the user reads it. */
export const checkStateWords = (state: CheckState): string => (state === 'cut-off' ? CUT_OFF_WORDS : state);

export interface CheckDiagnostic {
  file?: string | null;
  line?: number | null;
  col?: number | null;
  severity: 'error' | 'warning' | 'info' | string;
  code?: string | null;
  message: string;
}

export interface CheckFailedTest {
  name: string;
  message?: string | null;
  file?: string | null;
  line?: number | null;
}

export interface CheckRun {
  id: string;
  kind: CheckKind;
  tool: string;
  command?: string | null;
  argv?: string[] | null;
  cwd?: string | null;
  repoRoot?: string | null;
  processId?: string | null;
  /** The daemon's session manager the run's process belongs to (absent for a reported run). */
  sessionManagerId?: string | null;
  /** The window's session manager the run arrived through: which HOST it is on. Set by the store. */
  hostSessionManagerId?: string;
  startedAt: string;
  endedAt?: string | null;
  state: CheckState;
  exitCode?: number | null;
  /**
   * How it ended, as the daemon classified it (run-outcome.ts). `failed` with failing tests or errors is a
   * `failed-verdict` — a finding, not a failure of the terminal; only `alerts` is red and asks for attention.
   */
  outcome?: RunOutcome;
  counts: { errors: number; warnings: number; passed: number; failed: number; skipped: number };
  diagnostics: CheckDiagnostic[];
  failedTests: CheckFailedTest[];
  durationMs?: number | null;
  source?: string;
  truncated?: boolean;
  recovered?: boolean;
}

const KIND_ORDER: Record<CheckKind, number> = { build: 0, test: 1, lint: 2 };

/** Normalises one run off the wire, or null when it is not one. */
export function parseCheckRun(raw: unknown): CheckRun | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || typeof r.kind !== 'string' || typeof r.tool !== 'string' || typeof r.state !== 'string') return null;
  if (!(r.kind in KIND_ORDER)) return null;
  const c = (r.counts ?? {}) as Record<string, unknown>;
  const n = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) && v > 0 ? v : 0);
  return {
    ...(r as unknown as CheckRun),
    outcome: parseRunOutcome(r.outcome),
    counts: { errors: n(c.errors), warnings: n(c.warnings), passed: n(c.passed), failed: n(c.failed), skipped: n(c.skipped) },
    diagnostics: Array.isArray(r.diagnostics) ? (r.diagnostics as CheckDiagnostic[]).filter((d) => d && typeof d.message === 'string') : [],
    failedTests: Array.isArray(r.failedTests) ? (r.failedTests as CheckFailedTest[]).filter((t) => t && typeof t.name === 'string') : []
  };
}

/** Repository paths as the daemon compares them: separators and a trailing slash ignored, drive paths case-folded. */
export function samePath(a: string | null | undefined, b: string | null | undefined): boolean {
  const norm = (p: string | null | undefined) => {
    if (!p) return null;
    let s = p.trim().replace(/\\/g, '/');
    while (s.length > 1 && s.endsWith('/') && !/^[A-Za-z]:\/$/.test(s)) s = s.slice(0, -1);
    return /^[A-Za-z]:/.test(s) ? s.toLowerCase() : s;
  };
  const na = norm(a);
  return na !== null && na === norm(b);
}

/**
 * One row per (kind, tool): the newest run of each, build before test before lint. A run still going
 * replaces the finished one it follows — "running" is the news.
 */
export function latestPerTool(runs: readonly CheckRun[]): CheckRun[] {
  const byKey = new Map<string, CheckRun>();
  for (const r of runs) {
    const key = `${r.kind}\u001f${r.tool}`;
    const prev = byKey.get(key);
    if (!prev || Date.parse(r.startedAt) >= Date.parse(prev.startedAt)) byKey.set(key, r);
  }
  return [...byKey.values()].sort((a, b) => KIND_ORDER[a.kind] - KIND_ORDER[b.kind] || a.tool.localeCompare(b.tool));
}

/**
 * The shared activity vocabulary for a run: running → working; a run the machinery failed (the daemon's
 * `outcome.alerts`: a missing tool, a kill, a harness that could not read its results) → needs-input; anything
 * else that ended → ready. Failing tests or lint errors are a verdict the run DELIVERED: its findings are shown,
 * but the run did its job, so it never raises attention.
 */
export function checkActivityState(run: Pick<CheckRun, 'state' | 'outcome'>): ActivityState {
  if (run.state === 'running') return 'working';
  return outcomeAlerts(run.outcome) ? 'needs-input' : 'ready';
}

/** "2 errors · 1 warning", "2 failed · 10 passed", "passed": what a row says after its name. */
export function countsLabel(run: CheckRun): string {
  const c = run.counts;
  // What it had counted before it was cut off is no result: that it was cut off comes first.
  const parts: string[] = run.state === 'cut-off' ? [CUT_OFF_WORDS] : [];
  const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;
  if (c.errors) parts.push(plural(c.errors, 'error', 'errors'));
  if (c.warnings) parts.push(plural(c.warnings, 'warning', 'warnings'));
  if (c.failed) parts.push(`${c.failed} failed`);
  if (c.passed) parts.push(`${c.passed} passed`);
  if (c.skipped) parts.push(`${c.skipped} skipped`);
  if (parts.length === 0) return checkStateWords(run.state);
  return parts.join(' · ');
}

/**
 * The one-line status for a dock card or rail row: `build ✓ · test 2✗ · lint 3⚠`. A running kind says
 * `…`. Empty when there is nothing to say.
 */
export function compactSummary(runs: readonly CheckRun[]): string {
  const byKind = new Map<CheckKind, CheckRun>();
  for (const r of latestPerTool(runs)) {
    const prev = byKind.get(r.kind);
    // Of two tools of one kind, the worse news wins the slot: running, then failed.
    if (!prev || rank(r) > rank(prev)) byKind.set(r.kind, r);
  }
  return (['build', 'test', 'lint'] as CheckKind[])
    .filter((k) => byKind.has(k))
    .map((k) => `${k} ${mark(byKind.get(k)!)}`)
    .join(' · ');
}

function rank(r: CheckRun): number {
  return r.state === 'running' ? 3 : r.state === 'failed' ? 2 : r.state === 'cancelled' || r.state === 'cut-off' ? 0 : 1;
}

function mark(r: CheckRun): string {
  switch (r.state) {
    case 'running': return '…';
    case 'cancelled': case 'cut-off': return '–';
    case 'passed': return r.counts.warnings ? `✓ ${r.counts.warnings}⚠` : '✓';
    default: {
      // The machinery failed (the daemon says it alerts): the one ✗.
      if (outcomeAlerts(r.outcome)) return '✗';
      // A verdict: the findings in words, never a ✗ — the run did its job.
      if (r.counts.failed) return `${r.counts.failed} failed`;
      if (r.counts.errors) return `${r.counts.errors} ${r.counts.errors === 1 ? 'error' : 'errors'}`;
      if (r.counts.warnings) return `${r.counts.warnings}⚠`;
      return 'failed';
    }
  }
}

export interface DiagnosticGroup {
  file: string | null;
  diagnostics: CheckDiagnostic[];
  errors: number;
  warnings: number;
}

/** Diagnostics grouped by file (errors first within a file, then by line); file-less ones last. */
export function groupDiagnostics(diags: readonly CheckDiagnostic[]): DiagnosticGroup[] {
  const groups = new Map<string, DiagnosticGroup>();
  for (const d of diags) {
    const key = d.file ?? '';
    let g = groups.get(key);
    if (!g) groups.set(key, (g = { file: d.file ?? null, diagnostics: [], errors: 0, warnings: 0 }));
    g.diagnostics.push(d);
    if (d.severity === 'error') g.errors++;
    else if (d.severity === 'warning') g.warnings++;
  }
  const sev = (s: string) => (s === 'error' ? 0 : s === 'warning' ? 1 : 2);
  for (const g of groups.values())
    g.diagnostics.sort((a, b) => sev(a.severity) - sev(b.severity) || (a.line ?? 0) - (b.line ?? 0));
  return [...groups.values()].sort((a, b) =>
    (a.file === null ? 1 : 0) - (b.file === null ? 1 : 0) || b.errors - a.errors || (a.file ?? '').localeCompare(b.file ?? ''));
}

/** `src/a.ts:12` — a diagnostic's location as shown and clicked. */
export function locationLabel(file: string | null | undefined, line?: number | null, col?: number | null): string {
  if (!file) return '';
  return line ? (col ? `${file}:${line}:${col}` : `${file}:${line}`) : file;
}

/** The file part relative to the repository when it lies inside it, for a shorter label. */
export function relativeToRoot(file: string, root: string | null | undefined): string {
  if (!root) return file;
  const f = file.replace(/\\/g, '/');
  const r = root.replace(/\\/g, '/').replace(/\/+$/, '');
  const caseless = /^[A-Za-z]:/.test(r);
  const fc = caseless ? f.toLowerCase() : f;
  const rc = caseless ? r.toLowerCase() : r;
  return fc.startsWith(rc + '/') ? f.slice(r.length + 1) : file;
}

/**
 * The path to open for a diagnostic. A relative path is the TOOL's, relative to where it ran (its cwd),
 * so it is joined to the cwd; an absolute one is used as printed. Opening goes through the editor's own
 * file capability, with its rules — nothing here trusts the path.
 */
export function openPathFor(file: string, run: Pick<CheckRun, 'cwd' | 'repoRoot'>): string {
  if (/^([A-Za-z]:[\\/]|\/|\\\\)/.test(file)) return file;
  const base = run.cwd || run.repoRoot;
  if (!base) return file;
  const sep = base.includes('\\') && !base.includes('/') ? '\\' : '/';
  return base.replace(/[\\/]+$/, '') + sep + file.replace(/^\.[\\/]/, '');
}

/** "just now", "2m ago", "3h ago", "4d ago". */
export function agoLabel(iso: string | null | undefined, now: number): string {
  if (!iso) return '';
  const t = Date.parse(iso);
  if (!Number.isFinite(t)) return '';
  const s = Math.max(0, Math.round((now - t) / 1000));
  if (s < 45) return 'just now';
  const m = Math.round(s / 60);
  if (m < 60) return `${m}m ago`;
  const h = Math.round(m / 60);
  if (h < 36) return `${h}h ago`;
  return `${Math.round(h / 24)}d ago`;
}

/** "850ms", "12s", "2m 5s". */
export function durationLabel(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || ms < 0) return '';
  if (ms < 1000) return `${Math.round(ms)}ms`;
  const s = Math.round(ms / 1000);
  if (s < 60) return `${s}s`;
  return `${Math.floor(s / 60)}m ${s % 60}s`;
}

/** The headline for a failed run's notification. */
export function failureHeadline(run: CheckRun): string {
  return `${run.kind === 'test' ? 'Tests' : run.kind === 'lint' ? 'Lint' : 'Build'} failed (${run.tool})`;
}
