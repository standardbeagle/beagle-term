/**
 * The window's build chip and its panel (docs/features/build-status.md): what build is running and what is coming.
 *
 * The local daemon owns the data (`build.status`: its build, and what a deploy pipeline's status file says is coming,
 * with its verdicts — stale, describes the running build); the GUI backend adds its own build (`build:status`); the
 * update lifecycle is `update.svelte.ts`'s. This file is the pure half: it reads the reply defensively and decides the
 * words. It decides nothing the daemon has already decided.
 *
 * Silent by rule: the chip changes its text and colour, and nothing else ever happens — no toast, no notice. It is
 * plain (the short commit) unless changes wait or an update needs the user, then it takes the accent.
 */
import { day, dayTime } from '$lib/utils/formats.svelte';
import type { UpdateState } from '$lib/stores/update.svelte';
import { updateNeedsUser } from './app-menu';

export interface BuildInfo {
  version: string;
  commit: string | null;
  shortCommit: string | null;
  /** ISO date of the commit the build was made from, when the package stamped it. */
  commitDate: string | null;
  /** What kind of build it is, when it is not a public release: "development" follows main by itself. */
  channel?: string | null;
}

export interface DeployChange {
  number: number | null;
  title: string;
  url: string | null;
  commit: string | null;
  mergedAt: string | null;
}

export type PendingState = 'waiting-ci' | 'ci-running' | 'ci-failed' | 'ready' | 'deploying' | 'waiting';

export interface PendingChange extends DeployChange {
  state: PendingState;
  reason: string | null;
}

export interface DeployStatus {
  source: string | null;
  updatedAt: string | null;
  stale: boolean;
  deployedCommit: string | null;
  deployedAt: string | null;
  /** Whether the status file's deployed commit is the running build's; null when either is unknown. */
  describesRunning: boolean | null;
  summary: string | null;
  changes: DeployChange[];
  pending: PendingChange[];
}

export type DeployError = 'unreadable' | 'too-large' | 'invalid' | 'unsupported-version' | 'daemon-unavailable';

export interface BuildStatus {
  app: BuildInfo | null;
  daemon: BuildInfo | null;
  deploy: DeployStatus | null;
  deployError: DeployError | null;
}

const PENDING_STATES = new Set<string>(['waiting-ci', 'ci-running', 'ci-failed', 'ready', 'deploying', 'waiting']);
const DEPLOY_ERRORS = new Set<string>(['unreadable', 'too-large', 'invalid', 'unsupported-version', 'daemon-unavailable']);

function obj(v: unknown): Record<string, unknown> | null {
  return v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : null;
}
function str(v: unknown): string | null {
  return typeof v === 'string' && v.trim() !== '' ? v : null;
}
function num(v: unknown): number | null {
  return typeof v === 'number' && Number.isInteger(v) && v > 0 ? v : null;
}
/** Only an http(s) link is ever opened; the daemon already checks, and the page does not trust a hop it cannot see. */
function link(v: unknown): string | null {
  const s = str(v);
  return s && /^https?:\/\//i.test(s) ? s : null;
}

export function parseBuildInfo(v: unknown): BuildInfo | null {
  const o = obj(v);
  const version = str(o?.version);
  if (!o || !version) return null;
  const commit = str(o.commit);
  return {
    version,
    commit,
    shortCommit: str(o.shortCommit) ?? (commit ? commit.slice(0, 7) : null),
    commitDate: str(o.commitDate),
    channel: str(o.channel)
  };
}

function parseChange(v: unknown): DeployChange | null {
  const o = obj(v);
  const title = str(o?.title);
  if (!o || !title) return null;
  return { number: num(o.number), title, url: link(o.url), commit: str(o.commit), mergedAt: str(o.mergedAt) };
}

export function parseDeploy(v: unknown): DeployStatus | null {
  const o = obj(v);
  if (!o) return null;
  const list = <T>(raw: unknown, f: (x: unknown) => T | null): T[] =>
    Array.isArray(raw) ? raw.map(f).filter((x): x is T => x !== null) : [];
  return {
    source: str(o.source),
    updatedAt: str(o.updatedAt),
    stale: o.stale === true,
    deployedCommit: str(o.deployedCommit),
    deployedAt: str(o.deployedAt),
    describesRunning: typeof o.describesRunning === 'boolean' ? o.describesRunning : null,
    summary: str(o.summary),
    changes: list(o.changes, parseChange),
    pending: list(o.pending, (x) => {
      const c = parseChange(x);
      if (!c) return null;
      const p = obj(x)!;
      const state = str(p.state);
      return { ...c, state: (state && PENDING_STATES.has(state) ? state : 'waiting') as PendingState, reason: str(p.reason) };
    })
  };
}

/** The `build:status:result` payload, read defensively: anything unrecognised is dropped, never guessed at. */
export function parseBuildStatus(raw: unknown): BuildStatus {
  const o = obj(raw) ?? {};
  const err = str(o.deployError);
  return {
    app: parseBuildInfo(o.app),
    daemon: parseBuildInfo(o.daemon),
    deploy: parseDeploy(o.deploy),
    deployError: err ? ((DEPLOY_ERRORS.has(err) ? err : 'invalid') as DeployError) : null
  };
}

/** The build the window shows as "running": the app's own, else the daemon's. */
export function runningBuild(s: BuildStatus | null): BuildInfo | null {
  return s?.app ?? s?.daemon ?? null;
}

/** "Development build, today 11:20 AM": the kind of build and when its commit was made; null for a public release. */
export function channelLine(b: BuildInfo | null, now = Date.now()): string | null {
  if (b?.channel !== 'development') return null;
  const at = shortDate(b.commitDate, now);
  if (!at) return 'Development build';
  return `Development build, ${day(Date.parse(b.commitDate!)) === day(now) ? 'today ' : ''}${at}`;
}

/** The update state in words, or null when this install does not update itself (a dev or pushed build). */
export function updateLine(u: UpdateState, b: BuildInfo | null = null): string | null {
  // Never a public release: it could be older than this build whatever its number says.
  if (b?.channel === 'development') return 'Follows development by itself';
  if (u.manualUpgradeCommand && u.availableVersion) return `${u.availableVersion} is available — run the installer again to upgrade`;
  switch (u.phase) {
    case 'idle': return 'Up to date';
    case 'checking': return 'Checking for updates…';
    case 'available': return `${u.availableVersion ?? 'A new version'} is available${u.error ? `. ${u.error}` : ''}`;
    case 'downloading': return `Downloading ${u.availableVersion ?? 'the update'} — ${u.progress ?? 0}%`;
    case 'ready': return `${u.availableVersion ?? 'The update'} is ready — restart to install`;
    case 'error': return u.error ?? 'The last update check failed';
    default: return null;
  }
}

export interface ChipModel {
  label: string;
  /** Plain unless changes wait or an update needs the user. */
  accent: boolean;
  /** The tooltip: one line per fact. */
  title: string;
}

/** The status bar chip. */
export function chipModel(s: BuildStatus | null, u: UpdateState): ChipModel {
  const build = runningBuild(s);
  const base = build?.shortCommit ?? build?.version ?? (u.currentVersion || 'build');
  const waiting = s?.deploy?.pending.length ?? 0;
  const lines = [`Running BeagleTerm ${build?.version ?? u.currentVersion ?? ''}${build?.shortCommit ? ` (${build.shortCommit})` : ''}`.trim()];
  const channel = channelLine(build);
  if (channel) lines.push(channel);
  const upd = updateLine(u, build);
  if (upd) lines.push(upd);
  if (waiting > 0) lines.push(`${waiting} change${waiting === 1 ? '' : 's'} waiting to deploy`);
  lines.push('Click for details');

  let label = base;
  if (u.phase === 'downloading') label = `${base} · updating ${u.progress ?? 0}%`;
  else if (u.phase === 'ready') label = `${base} · restart to update`;
  else if (updateNeedsUser(u)) label = `${base} · update available`;
  else if (waiting > 0) label = `${base} · ${waiting} waiting`;
  return { label, accent: waiting > 0 || updateNeedsUser(u) || u.phase === 'downloading', title: lines.join('\n') };
}

/** Why a change waits, in words: the pipeline's own reason first, else the state's. */
export function pendingReason(p: PendingChange): string {
  if (p.reason) return p.reason;
  switch (p.state) {
    case 'waiting-ci': return 'Waiting for CI';
    case 'ci-running': return 'CI running';
    case 'ci-failed': return 'CI failed — will not deploy until fixed';
    case 'ready': return 'Ready — waiting for the next deploy';
    case 'deploying': return 'Deploying now';
    default: return 'Waiting';
  }
}

/** A deploy error in words: the codes are the daemon's allowlist, the words are the page's. */
export function deployErrorText(e: DeployError): string {
  switch (e) {
    case 'unreadable': return 'The deploy status file could not be read.';
    case 'too-large': return 'The deploy status file is too large to read.';
    case 'unsupported-version': return 'The deploy status file is from a newer format.';
    case 'daemon-unavailable': return 'The session server did not answer; showing this window\'s build only.';
    default: return 'The deploy status file is not valid.';
  }
}

/** "3h ago", "just now": coarse on purpose. */
export function ago(iso: string | null, now = Date.now()): string | null {
  if (!iso) return null;
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return null;
  const s = Math.max(0, Math.round((now - t) / 1000));
  if (s < 60) return 'just now';
  const m = Math.round(s / 60);
  if (m < 60) return `${m}m ago`;
  const h = Math.round(m / 60);
  if (h < 48) return `${h}h ago`;
  return `${Math.round(h / 24)}d ago`;
}

/** A time for the build line ("Dec 13, 09:12"; today, only "09:12"). */
export function shortDate(iso: string | null, now = Date.now()): string | null {
  if (!iso) return null;
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return null;
  return dayTime(t, now);
}

/** Whether the window and its session server run different builds (shown, since it explains odd behaviour). */
export function buildsDiffer(s: BuildStatus | null): boolean {
  const a = s?.app;
  const d = s?.daemon;
  if (!a || !d) return false;
  if (a.commit && d.commit) return a.commit !== d.commit;
  return a.version !== d.version;
}
