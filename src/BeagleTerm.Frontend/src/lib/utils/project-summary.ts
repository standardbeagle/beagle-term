/**
 * The project view's page-side rules, all pure: making a host's reply safe to hold, merging hosts into
 * the window's projects, the ring state, and the words and marks the sections draw. Nothing here decides
 * what the daemon decides (which projects, a check's trend, a flaky suspect, a turn's links) — it only
 * merges hosts the way the project registry does (by `windowKeyOf`) and formats.
 *
 * Shared by the desktop sidebar's mini view, the detail panel and (next) the mobile project screen.
 */
import { resolveActivityState, type ActivityState } from './activity-state';
import { readWhy } from './activity-why';
import { hostLabelOf } from './host-name';
import { readPrompt } from './prompt-answer';
import { checkStateWords } from './checks';
import { windowKeyOf } from './rail-projects';
import type {
  CheckState, DaemonProjectState, ProjectCheckRun, ProjectCheckTrend, ProjectChecks, ProjectCounts, ProjectFeature,
  ProjectResources, ProjectSummary, ProjectSummaryHost, ProjectTerminal, ProjectTiming, ProjectTurn, ProjectView
} from '$lib/types/project-summary';

// ---- parsing: a host's reply made safe to hold --------------------------------------------------------------

const num = (v: unknown, d = 0): number => (typeof v === 'number' && Number.isFinite(v) ? v : d);
const numOrNull = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const str = (v: unknown): string | null => (typeof v === 'string' ? v : null);
const arr = (v: unknown): unknown[] => (Array.isArray(v) ? v : []);
const obj = (v: unknown): Record<string, unknown> => (v && typeof v === 'object' ? (v as Record<string, unknown>) : {});
const DAEMON_STATES = new Set<string>(['needs-input', 'working', 'idle', 'unknown']);
const state = (v: unknown): DaemonProjectState => (typeof v === 'string' && DAEMON_STATES.has(v) ? (v as DaemonProjectState) : 'unknown');
const CHECK_STATES = new Set<string>(['running', 'passed', 'failed', 'cancelled', 'cut-off']);
const checkState = (v: unknown): CheckState => (typeof v === 'string' && CHECK_STATES.has(v) ? (v as CheckState) : 'cancelled');
const ports = (v: unknown): number[] => arr(v).filter((p): p is number => typeof p === 'number' && Number.isInteger(p));
const strings = (v: unknown): string[] => arr(v).filter((s): s is string => typeof s === 'string');

function parseTiming(v: unknown): ProjectTiming {
  const t = obj(v);
  return {
    activeSinceMs: numOrNull(t.activeSinceMs), workingMs: num(t.workingMs), needsInputMs: num(t.needsInputMs), idleMs: num(t.idleMs),
    lastNeedsInputAtMs: numOrNull(t.lastNeedsInputAtMs), needsInputSinceMs: numOrNull(t.needsInputSinceMs)
  };
}

const COUNT_KEYS: Array<keyof ProjectCounts> = [
  'terminals', 'agents', 'agentsWorking', 'agentsNeedsInput', 'agentsIdle', 'agentsUnknown', 'unreadNotices',
  'operationsRunning', 'operationsDone', 'operationsFailed', 'operationsCancelled', 'checksRunning',
  'operationsWithFindings'
];

function parseCounts(v: unknown): ProjectCounts {
  const c = obj(v);
  return Object.fromEntries(COUNT_KEYS.map((k) => [k, num(c[k])])) as unknown as ProjectCounts;
}

function parseTerminal(v: unknown): ProjectTerminal | null {
  const t = obj(v);
  if (typeof t.processId !== 'string') return null;
  const why = readWhy(t.why);
  const prompt = readPrompt(t.prompt);
  return {
    processId: t.processId, name: str(t.name) ?? t.processId, agent: str(t.agent), state: state(t.state), branch: str(t.branch),
    root: str(t.root), startedAtMs: num(t.startedAtMs), stateSinceMs: numOrNull(t.stateSinceMs), cpuPercent: numOrNull(t.cpuPercent),
    rssBytes: numOrNull(t.rssBytes), procs: num(t.procs), ports: ports(t.ports), workingMs: num(t.workingMs),
    needsInputMs: num(t.needsInputMs), idleMs: num(t.idleMs), lastNeedsInputAtMs: numOrNull(t.lastNeedsInputAtMs),
    ...(why ? { why } : {}),
    ...(prompt ? { prompt } : {})
  };
}

function parseRun(v: unknown): ProjectCheckRun | null {
  const r = obj(v);
  if (typeof r.id !== 'string') return null;
  return {
    id: r.id, kind: str(r.kind) ?? 'check', tool: str(r.tool) ?? '', state: checkState(r.state), startedAtMs: num(r.startedAtMs),
    durationMs: numOrNull(r.durationMs), passed: num(r.passed), failed: num(r.failed), skipped: num(r.skipped), errors: num(r.errors),
    warnings: num(r.warnings), processId: str(r.processId)
  };
}

function parseTrend(v: unknown): ProjectCheckTrend {
  const t = obj(v);
  const dir = t.direction;
  return {
    kind: str(t.kind) ?? 'check', tool: str(t.tool) ?? '', runs: num(t.runs), passedRuns: num(t.passedRuns), failedRuns: num(t.failedRuns),
    medianDurationMs: numOrNull(t.medianDurationMs),
    direction: dir === 'improving' || dir === 'worsening' || dir === 'steady' ? dir : 'unknown',
    outcomes: arr(t.outcomes).map(checkState), durationsMs: arr(t.durationsMs).map(numOrNull)
  };
}

function parseChecks(v: unknown): ProjectChecks {
  const c = obj(v);
  return {
    recent: arr(c.recent).map(parseRun).filter((r): r is ProjectCheckRun => r !== null),
    trends: arr(c.trends).map(parseTrend),
    flaky: arr(c.flaky).flatMap((f) => {
      const x = obj(f);
      return typeof x.name === 'string'
        ? [{ name: x.name, tool: str(x.tool) ?? '', failures: num(x.failures), runs: num(x.runs), lastFailedAtMs: num(x.lastFailedAtMs) }]
        : [];
    })
  };
}

function parseFeature(v: unknown): ProjectFeature | null {
  const f = obj(v);
  if (typeof f.root !== 'string') return null;
  const c = obj(f.lastCommit);
  return {
    root: f.root, branch: str(f.branch), isLinkedWorktree: f.isLinkedWorktree === true, agents: num(f.agents), terminals: num(f.terminals),
    lastCommit: typeof c.sha === 'string' ? { sha: c.sha, subject: str(c.subject) ?? '', atMs: num(c.atMs) } : null
  };
}

function parseTurn(v: unknown): ProjectTurn | null {
  const t = obj(v);
  if (typeof t.id !== 'string' || typeof t.processId !== 'string') return null;
  const o = t.outcome;
  return {
    id: t.id, processId: t.processId, agent: str(t.agent), promptAtMs: num(t.promptAtMs), prompt: str(t.prompt),
    endedAtMs: numOrNull(t.endedAtMs), outcome: o === 'finished' || o === 'superseded' || o === 'gone' ? o : 'running',
    files: strings(t.files), filesTotal: num(t.filesTotal), checkIds: strings(t.checkIds), operationIds: strings(t.operationIds),
    live: t.live === true
  };
}

/** One project from a host's reply, or null when it is not one. */
export function parseProjectSummary(v: unknown): ProjectSummary | null {
  const p = obj(v);
  if (typeof p.key !== 'string' || typeof p.name !== 'string') return null;
  const r = obj(p.resources);
  return {
    key: p.key, name: p.name, kind: p.kind === 'folder' ? 'folder' : 'git', state: state(p.state),
    timing: parseTiming(p.timing), counts: parseCounts(p.counts),
    resources: { measured: r.measured === true, cpuPercent: numOrNull(r.cpuPercent), rssBytes: numOrNull(r.rssBytes), ports: ports(r.ports) },
    terminals: arr(p.terminals).map(parseTerminal).filter((t): t is ProjectTerminal => t !== null),
    checks: parseChecks(p.checks),
    features: arr(p.features).map(parseFeature).filter((f): f is ProjectFeature => f !== null),
    turns: arr(p.turns).map(parseTurn).filter((t): t is ProjectTurn => t !== null)
  };
}

/** A `project:summary` reply's hosts, made safe to hold. */
export function parseSummaryHosts(v: unknown): ProjectSummaryHost[] {
  return arr(obj(v).hosts).flatMap((h) => {
    const x = obj(h);
    if (typeof x.hostKey !== 'string') return [];
    const s = x.summary ? obj(x.summary) : null;
    return [{
      hostKey: x.hostKey,
      label: str(x.label) ?? x.hostKey,
      kind: str(x.kind) ?? '',
      error: str(x.error),
      unsupported: x.unsupported === true,
      summary: s
        ? {
            at: num(s.at), daemonInstanceId: str(s.daemonInstanceId) ?? '', promptsShown: s.promptsShown === true, detail: s.detail === true,
            projects: arr(s.projects).map(parseProjectSummary).filter((p): p is ProjectSummary => p !== null)
          }
        : null
    }];
  });
}

// ---- merging hosts -------------------------------------------------------------------------------------------

const RANK: Record<DaemonProjectState, number> = { 'needs-input': 0, working: 1, idle: 2, unknown: 3 };

/** The state of several parts: the one that most needs the user. */
export function worstState(states: DaemonProjectState[]): DaemonProjectState {
  return states.reduce<DaemonProjectState>((w, s) => (RANK[s] < RANK[w] ? s : w), 'unknown');
}

const minOrNull = (xs: Array<number | null>) => { const v = xs.filter((x): x is number => x !== null); return v.length ? Math.min(...v) : null; };
const maxOrNull = (xs: Array<number | null>) => { const v = xs.filter((x): x is number => x !== null); return v.length ? Math.max(...v) : null; };
const sumOrNull = (xs: Array<number | null>) => { const v = xs.filter((x): x is number => x !== null); return v.length ? v.reduce((a, b) => a + b, 0) : null; };

/**
 * Every host's projects as the window's projects: one per window key (an origin key is the same on every
 * host, so one repository's hosts merge; a repo or folder key stays its host's). Counts and times add up,
 * lists concatenate with each row tagged by its host, recent runs interleave newest first. Ordered the
 * way the daemon orders its own: needs-you first, then by agents, terminals, name.
 * A computer connected twice (by its alias and by its address) answers twice from one daemon: the first counts. A key
 * of the second connection's own stays, since its terminals open the project by it.
 */
export function mergeProjects(hosts: ProjectSummaryHost[]): ProjectView[] {
  const byKey = new Map<string, ProjectView>();
  const counted = new Set<string>();
  for (const host of hosts) {
    const daemon = host.summary?.daemonInstanceId;
    for (const p of host.summary?.projects ?? []) {
      const key = windowKeyOf(p.key, host.hostKey);
      if (daemon) {
        if (counted.has(`${daemon}|${key}`)) continue;
        counted.add(`${daemon}|${key}`);
      }
      const tag = { hostKey: host.hostKey, hostLabel: host.label };
      const prior = byKey.get(key);
      const part = { ...tag, summary: p };
      const heldBy = host.summary?.promptsShown ? [] : [tag];
      const recent = p.checks.recent.map((r) => ({ ...r, ...tag }));
      const trends = p.checks.trends.map((t) => ({ ...t, ...tag }));
      const flaky = p.checks.flaky.map((f) => ({ ...f, ...tag }));
      if (!prior) {
        byKey.set(key, {
          key, name: p.name, kind: p.kind, state: p.state, parts: [part], timing: p.timing, counts: p.counts, resources: p.resources,
          terminals: p.terminals.map((t) => ({ ...t, ...tag })), checks: { recent, trends, flaky },
          features: p.features.map((f) => ({ ...f, ...tag })), turns: p.turns.map((t) => ({ ...t, ...tag })),
          promptsHeldBy: heldBy
        });
        continue;
      }
      const parts = [...prior.parts, part];
      const all = parts.map((x) => x.summary);
      const counts = Object.fromEntries(COUNT_KEYS.map((k) => [k, all.reduce((n, s) => n + s.counts[k], 0)])) as unknown as ProjectCounts;
      const resources: ProjectResources = {
        measured: all.some((s) => s.resources.measured),
        cpuPercent: sumOrNull(all.map((s) => s.resources.cpuPercent)),
        rssBytes: sumOrNull(all.map((s) => s.resources.rssBytes)),
        ports: [...new Set(all.flatMap((s) => s.resources.ports))].sort((a, b) => a - b)
      };
      byKey.set(key, {
        ...prior,
        state: worstState(all.map((s) => s.state)),
        parts,
        counts,
        resources,
        timing: {
          activeSinceMs: minOrNull(all.map((s) => s.timing.activeSinceMs)),
          workingMs: all.reduce((n, s) => n + s.timing.workingMs, 0),
          needsInputMs: all.reduce((n, s) => n + s.timing.needsInputMs, 0),
          idleMs: all.reduce((n, s) => n + s.timing.idleMs, 0),
          lastNeedsInputAtMs: maxOrNull(all.map((s) => s.timing.lastNeedsInputAtMs)),
          needsInputSinceMs: minOrNull(all.map((s) => s.timing.needsInputSinceMs))
        },
        terminals: [...prior.terminals, ...p.terminals.map((t) => ({ ...t, ...tag }))],
        features: [...prior.features, ...p.features.map((f) => ({ ...f, ...tag }))],
        turns: [...prior.turns, ...p.turns.map((t) => ({ ...t, ...tag }))].sort((a, b) => b.promptAtMs - a.promptAtMs),
        checks: {
          recent: [...prior.checks.recent, ...recent].sort((a, b) => b.startedAtMs - a.startedAtMs).slice(0, 10),
          trends: [...prior.checks.trends, ...trends],
          flaky: [...prior.checks.flaky, ...flaky].sort((a, b) => b.failures - a.failures)
        },
        promptsHeldBy: [...prior.promptsHeldBy, ...heldBy]
      });
    }
  }
  return [...byKey.values()].sort((a, b) =>
    RANK[a.state] - RANK[b.state] || b.counts.agents - a.counts.agents || b.counts.terminals - a.counts.terminals
    || a.name.localeCompare(b.name));
}

// ---- the shared vocabulary -----------------------------------------------------------------------------------

/**
 * A project's ring, in the shared vocabulary. The host could not be asked → disconnected; an agent waiting on
 * the user → needs-input; anything working (an agent, a check, an operation) → working; otherwise ready.
 * Never `stalled`: the summary carries no per-output time, and a stall that is not measured is not reported.
 */
export function projectActivityState(p: Pick<ProjectView, 'state' | 'counts'>, connected = true): ActivityState {
  const now = Date.now();
  return resolveActivityState({
    connected,
    blockedOnUser: p.state === 'needs-input' || p.counts.agentsNeedsInput > 0,
    busy: p.state === 'working' || p.counts.agentsWorking > 0 || p.counts.checksRunning > 0 || p.counts.operationsRunning > 0,
    lastActivityAt: now,
    now
  });
}

/** A terminal's ring, from the daemon's classification. */
export function terminalActivityState(s: DaemonProjectState): ActivityState {
  return projectActivityState({ state: s, counts: { agentsNeedsInput: 0, agentsWorking: 0, checksRunning: 0, operationsRunning: 0 } as ProjectCounts });
}

// ---- words ---------------------------------------------------------------------------------------------------

/** "3h 12m", "45s", "2d 4h": a duration, never negative. */
export function durationText(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || !Number.isFinite(ms)) return '–';
  const s = Math.max(0, Math.round(ms / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  if (h < 48) return `${h}h ${m % 60}m`;
  return `${Math.floor(h / 24)}d ${h % 24}h`;
}

/** "5m ago" from an epoch-ms time; '' for none. */
export function agoText(at: number | null | undefined, now: number): string {
  if (at === null || at === undefined || !Number.isFinite(at)) return '';
  return `${durationText(now - at)} ago`;
}

/** What the window holds of the daemons' shared post record (`notices` in posts.svelte.ts): the one source of read. */
export interface SharedNoticeRead {
  /** Whether the host's posts have been listed (and its post feed followed) by this window. */
  listed(hostKey: string): boolean;
  /** Unread notices in a project's queue, by the window's project key. */
  unreadCount(windowKey: string): number;
}

/**
 * A project's counts with its unread notices read from the shared post record, not from the summary. The summary's
 * `unreadNotices` is the daemon's count at the moment it was asked (polled every few seconds); the post record is the
 * same daemon fact followed live (`post:changed`), so a notice read in another window, on the phone, or here drops the
 * project's count at once and agrees with the rail's and the queue's. Until every host of the project has been listed
 * here the summary's number is all there is, and it is kept.
 */
export function countsWithSharedRead(view: Pick<ProjectView, 'key' | 'counts' | 'parts'>, shared: SharedNoticeRead): ProjectCounts {
  if (view.parts.length === 0 || !view.parts.every((p) => shared.listed(p.hostKey))) return view.counts;
  return { ...view.counts, unreadNotices: shared.unreadCount(view.key) };
}

/** The view with the parts of `hostKeys` only, its sums and lists made again from those; null when none of them has a part. */
export function onlyHosts(view: ProjectView, hostKeys: string[]): ProjectView | null {
  const kept = view.parts.filter((p) => hostKeys.includes(p.hostKey));
  if (kept.length === view.parts.length) return view;
  const held = new Set(view.promptsHeldBy.map((h) => h.hostKey));
  return mergeProjects(kept.map((p) => ({
    hostKey: p.hostKey, label: p.hostLabel, kind: '', error: null, summary: { at: 0, daemonInstanceId: '', detail: true, promptsShown: !held.has(p.hostKey), projects: [p.summary] }
  })))[0] ?? null;
}

/** The compact badges of a mini row, in priority order: what needs you, then what runs, then what there is. */
export interface CountBadge { id: string; text: string; label: string; tone: 'attention' | 'busy' | 'failed' | 'plain' }

export function countBadges(c: ProjectCounts): CountBadge[] {
  const b: CountBadge[] = [];
  const needs = `${c.agentsNeedsInput} need${c.agentsNeedsInput === 1 ? 's' : ''} you`;
  if (c.agentsNeedsInput > 0) b.push({ id: 'waiting', text: needs, label: needs, tone: 'attention' });
  if (c.unreadNotices > 0) b.push({ id: 'notices', text: `✉${c.unreadNotices}`, label: `${c.unreadNotices} unread notice${c.unreadNotices === 1 ? '' : 's'}`, tone: 'attention' });
  // Words, not `1/1A 1T` (core-state UI, Decision 7): how many agents; the breakdown is the tooltip.
  if (c.agents > 0) b.push({ id: 'agents', text: `${c.agents} agent${c.agents === 1 ? '' : 's'}`, label: `${c.agentsWorking} of ${c.agents} agent${c.agents === 1 ? '' : 's'} working · ${c.terminals} terminal${c.terminals === 1 ? '' : 's'}`, tone: c.agentsWorking > 0 ? 'busy' : 'plain' });
  const running = c.operationsRunning + c.checksRunning;
  if (running > 0) b.push({ id: 'running', text: `▶${running}`, label: `${running} check${running === 1 ? '' : 's'} or operation${running === 1 ? '' : 's'} running`, tone: 'busy' });
  // Failed is the machinery's fault only (the daemon's outcome); an operation that ran and reported failing tests
  // delivered its result, so it is a finding in a plain tone, never the red failed badge.
  if (c.operationsFailed > 0) b.push({ id: 'failed', text: `✕${c.operationsFailed}`, label: `${c.operationsFailed} operation${c.operationsFailed === 1 ? '' : 's'} failed`, tone: 'failed' });
  if (c.operationsWithFindings > 0) b.push({ id: 'findings', text: `◆${c.operationsWithFindings}`, label: `${c.operationsWithFindings} operation${c.operationsWithFindings === 1 ? '' : 's'} reported findings`, tone: 'plain' });
  // The terminal count only when there are no agents to name (then it is the one count left to say).
  if (c.agents === 0 && c.terminals > 0) b.push({ id: 'terminals', text: `${c.terminals} terminal${c.terminals === 1 ? '' : 's'}`, label: `${c.terminals} terminal${c.terminals === 1 ? '' : 's'}`, tone: 'plain' });
  return b;
}

/** The project's terminals that wait on the user, the longest wait first; one with no known start comes last. */
export function waitingTerminals(p: Pick<ProjectView, 'terminals'>): ProjectView['terminals'] {
  return p.terminals.filter((t) => t.state === 'needs-input')
    .sort((a, b) => (a.stateSinceMs ?? Infinity) - (b.stateSinceMs ?? Infinity) || a.processId.localeCompare(b.processId));
}

/** What the project waits on the user for, in one line: the longest-waiting question, and how many more. Null for none. */
export function waitingReason(p: Pick<ProjectView, 'terminals'>): string | null {
  const [first, ...rest] = waitingTerminals(p);
  if (!first?.why?.detail) return null;
  return rest.length > 0 ? `${first.why.detail} (and ${rest.length} more)` : first.why.detail;
}

/** "tests 38/40 · 12s" — a run in a few words. */
export function runText(r: ProjectCheckRun): string {
  const what = `${r.kind}${r.tool ? ` (${r.tool})` : ''}`;
  if (r.state === 'running') return `${what} running`;
  const counted = r.passed + r.failed > 0 ? ` ${r.passed}/${r.passed + r.failed}` : r.errors > 0 ? ` ${r.errors} error${r.errors === 1 ? '' : 's'}` : '';
  return `${what} ${checkStateWords(r.state)}${counted}${r.durationMs !== null ? ` · ${durationText(r.durationMs)}` : ''}`;
}

export const TREND_WORD: Record<ProjectCheckTrend['direction'], string> = {
  improving: 'improving', worsening: 'getting worse', steady: 'steady', unknown: 'too few runs'
};

export const TURN_OUTCOME_WORD: Record<ProjectTurn['outcome'], string> = {
  running: 'running', finished: 'finished', superseded: 'interrupted by the next prompt', gone: 'terminal ended'
};

/** One run per bar for a sparkline: the newest last, its height its duration against the longest. */
export interface RunBar { state: CheckState; height: number; title: string }

/**
 * The mini row's sparkline: the project's last runs across every check, oldest first, each a bar coloured by
 * outcome and as tall as its duration (relative to the longest shown; a run with no duration is a stub).
 */
export function runBars(recentNewestFirst: Array<ProjectCheckRun & { hostKey?: string; hostLabel?: string }>, max = 10): RunBar[] {
  const runs = recentNewestFirst.slice(0, max).reverse();
  const longest = Math.max(1, ...runs.map((r) => r.durationMs ?? 0));
  return runs.map((r) => ({
    state: r.state,
    height: r.durationMs === null ? 0.25 : Math.max(0.25, r.durationMs / longest),
    title: r.hostKey && r.hostKey !== 'local' ? `${runText(r)} · ${hostLabelOf(r.hostKey, r.hostLabel)}` : runText(r)
  }));
}

/** The prompt's first line, clipped, for a collapsed timeline row. */
export function promptHeadline(prompt: string | null, max = 120): string {
  if (!prompt) return '(prompt not shown)';
  const line = prompt.split(/\r?\n/).find((l) => l.trim().length > 0)?.trim() ?? '';
  return line.length <= max ? line : `${line.slice(0, max - 1)}…`;
}

/** The share of the agents' observed time spent in each state, as whole percents that add to 100 (or all 0). */
export function timeShares(t: Pick<ProjectTiming, 'workingMs' | 'needsInputMs' | 'idleMs'>): { working: number; needsInput: number; idle: number } {
  const total = t.workingMs + t.needsInputMs + t.idleMs;
  if (total <= 0) return { working: 0, needsInput: 0, idle: 0 };
  const working = Math.round((100 * t.workingMs) / total);
  const needsInput = Math.round((100 * t.needsInputMs) / total);
  return { working, needsInput, idle: Math.max(0, 100 - working - needsInput) };
}
