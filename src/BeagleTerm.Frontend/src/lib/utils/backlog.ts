/**
 * The agent backlog as the window shows it: each host's daemon owns a queue of agent sessions
 * (claude / agy terminals) per project, starts them as capacity frees, and tells this window what it
 * did (`backlog:changed` / `backlog:removed` / `backlog:state`). The daemon decides — admission,
 * order, which project a path is in. This module only reads its records: parse, order, group, and
 * say them in the app's shared vocabulary.
 *
 * Pure and DOM-free, so the rules are tested without a component tree.
 */
import { dayTime } from '$lib/utils/formats.svelte';
import { askText } from '$lib/utils/ask-text';
import { resolveActivityState, ACTIVITY_STATE_LABEL, type ActivityState } from './activity-state';
import { readWhy, type ActivityWhy } from './activity-why';
import { parsePlanning, parsePlans, type BacklogPlans, type ItemPlanning } from './backlog-planning';

export type BacklogAgent = 'claude' | 'agy';
export type BacklogPriority = 'urgent' | 'high' | 'normal' | 'low';
/** `entered` and `ready` on a host that plans its items first; `queued` on one that starts them without a plan. */
export type BacklogState = 'queued' | 'entered' | 'ready' | 'starting' | 'running' | 'finished' | 'failed';
export type BacklogActivity = 'working' | 'needs-input' | 'ready';

export const BACKLOG_AGENTS: readonly BacklogAgent[] = ['claude', 'agy'];
export const BACKLOG_PRIORITIES: readonly BacklogPriority[] = ['urgent', 'high', 'normal', 'low'];

/** What an agent is started on. Null: what its CLI is set to. */
export interface BacklogStart {
  /** Null: none was chosen, and its host picks one at the start. */
  agent: BacklogAgent | string | null;
  model: string | null;
  effort: string | null;
}

/** What a host's daemon can start an agent with. */
export interface BacklogAgentTakes {
  agent: string;
  models: string[];
  efforts: string[];
  /** A model's name says the effort: one of the two, never both. */
  effortInModel: boolean;
}

/** Items with `tag` in their tracker start on this. */
export interface BacklogTagRule extends BacklogStart {
  tag: string;
}

/** What a source's items start, by their tags. */
export interface BacklogSourceStart extends BacklogStart {
  rules: BacklogTagRule[];
  /** agy asks only before risky commands, in a worktree of its own only. */
  skipPermissions: boolean;
}

/** The daemon's bounds (wire contract): enforced here only so the form can say so before sending. */
export const MAX_PROMPT_CHARS = 16_000;
export const MAX_TITLE_CHARS = 120;

/** The daemon's account of an idle agent's slot (DESIGN.md §5.2). `held: false`: it does not count; `finished`: it is done and waits for the user. */
export interface BacklogSlot {
  /** It counts towards the running cap. */
  held: boolean;
  /** Its agent is done. One that only waits, for you or for work elsewhere, can be free without being done. */
  finished: boolean;
  idleSince: string | null;
  text: string | null;
}

/** What becomes of a finished agent's session (DESIGN.md §5.4): it stays open for a reason, or closes itself. The daemon decides and words it. */
export interface BacklogClose {
  step: 'keptOpen' | 'closing' | 'closed';
  text: string;
  /** Since when it is so; for a closed one, when its session closed. Null from a daemon that did not say. */
  at: string | null;
}

/** A file attached to an item. Where it lies is its host's matter. */
export interface BacklogFile { name: string; bytes: number }

export interface BacklogItem {
  id: string;
  /** The daemon's project key (`origin:…`, `repo:…`, `folder:…`). */
  project: string;
  projectName: string;
  /** Null: none was chosen; its host picks one when it starts. */
  agent: BacklogAgent | string | null;
  /** No host was chosen: it waits here until a connected host takes it. */
  unassignedHost: boolean;
  /** Absent: none. */
  files?: BacklogFile[];
  model: string | null;
  effort: string | null;
  /** The daemon's words on an agent that is to ask only before risky commands. Null: it asks as ever. */
  permissionsText: string | null;
  prompt: string;
  title: string;
  cwd: string | null;
  priority: BacklogPriority;
  rank: number;
  state: BacklogState;
  reason: string | null;
  waitingFor: string | null;
  waitingText: string | null;
  /** The terminal (daemon process id) once started. */
  processId: string | null;
  activity: BacklogActivity | null;
  /** Why its terminal is there: what it asks when it waits on the user (the daemon's `ActivityWhy`). */
  why: ActivityWhy | null;
  /** A running item whose agent is not working: whether it still counts towards the running cap, and the daemon's words. */
  slot: BacklogSlot | null;
  /** Its agent runs and has done nothing yet: what its screen waits for, in the daemon's words. Null for every other item. */
  notBegun: string | null;
  /** Null while its agent works, and from a daemon that closes nothing by itself. */
  close: BacklogClose | null;
  /** It ended, and its agent can go on in the conversation it had (the daemon's word). */
  canReopen: boolean;
  /** What its agent said last once it was finished, or the end of it: it can be read when the terminal is gone. */
  lastMessage: string | null;
  attempts: number;
  createdAt: string;
  startedAt: string | null;
  endedAt: string | null;
  exitCode: number | null;
  /** Its agent or the user said that it ends without solving its task: that is not done, whatever the exit code. */
  unsolved: boolean;
  /** Its agent ended and never said how: the daemon's words, with the way to settle it. Its task is not done. Null: nothing is missing. */
  unclosed: string | null;
  /** It settles all that is left over in its project, so no leftover holds it. */
  settlesBranches: boolean;
  /** The daemon's own name for its host (display only; the window keys hosts itself). */
  host: string | null;
  /** The folder its terminal ran in: the project's checkout, or its worktree. */
  ranIn: string | null;
  /** The worktree it got because another item or an agent worked in the checkout (DESIGN.md §5.1). */
  worktree: BacklogWorktree | null;
  /** Worktrees of its earlier starts that were kept, oldest first. */
  keptWorktrees: BacklogWorktree[];
  /** Where it came from: a window, a client, or an external tracker it was imported from (DESIGN.md §8). */
  source: BacklogItemSource | null;
  /** Its lease in that tracker, once claimed. */
  lease: BacklogLease | null;
  /** Its plan, and what keeps it from being ready. Null on a host that starts items without a plan. */
  planning: ItemPlanning | null;
}

export interface BacklogItemSource {
  /** `window`, `client`, `bctl`, or an adapter's kind (`worktrack`). */
  kind: string;
  /** The tracker's id for it. */
  ref: string | null;
  /** A link back to it (http(s) only). */
  url: string | null;
  /** The configured source that imported it. */
  sourceId: string | null;
}

export type BacklogLeaseState = 'held' | 'lost' | 'completed' | 'released';

export interface BacklogLease {
  state: BacklogLeaseState;
  expiresAt: string | null;
  note: string | null;
}

/** A configured source on a host: an adapter kind bound to a project, and what its last pull found. */
export interface BacklogSourceInfo extends BacklogSourceStart {
  id: string;
  kind: string;
  project: string;
  projectName: string;
  settings: Record<string, string>;
  createdAt: string;
  dismissed: number;
  status: BacklogSourceStatus;
}

export interface BacklogSourceStatus {
  lastPullAt: string | null;
  lastError: string | null;
  ready: number;
  imported: number;
  skipped: number;
  lastSkip: string | null;
  queued: number;
  running: number;
}

/** An adapter the host's daemon has, and the settings it asks for. */
export interface BacklogSourceKind {
  kind: string;
  settings: Array<{ name: string; required: boolean; help: string }>;
}

export interface BacklogWorktree {
  path: string;
  branch: string;
  /** `active`, `removed`, or `kept: …` (it holds work that is not on main). */
  state: string | null;
}

export interface BacklogPaused {
  global: boolean;
  projects: string[];
}

export interface BacklogCapacity {
  provider: string | null;
  state: string | null;
  text: string | null;
}

/** What one host's daemon said about its backlog as a whole. */
/** The agent and priority the user last chose for a project on a host, from any window or phone. */
export interface BacklogChoice {
  /** The daemon's project key. */
  project: string;
  /** Null: they left it to the host. */
  agent: BacklogAgent | null;
  priority: BacklogPriority;
  /** Epoch ms. */
  at: number;
}

/** What an Add form starts with, as the host's daemon remembers it. */
export interface BacklogChoices {
  /** The latest first. */
  projects: BacklogChoice[];
  /** The host last added to from a window of that computer, by its connection key. */
  host: { host: string; at: number } | null;
}

export interface BacklogHostState {
  /** Absent: a daemon that remembers none. */
  choices?: BacklogChoices;
  paused: BacklogPaused;
  maxRunning: number;
  /** Nobody set a number: `maxRunning` is only the most there may ever be, and the machine's room and the accounts decide. Absent: it is set, or an older daemon. */
  limitOpen?: boolean;
  /** Why the host's settings file does not count. Absent: it does. */
  settingsProblem?: string;
  running: number;
  /** Running items whose agent is done and no longer counts: their terminals wait for the user. */
  finishedWaiting: number;
  /** Threads of `/claude` chats among `running`: they share the limit. Absent: none, or an older daemon. */
  threads?: number;
  capacity: BacklogCapacity | null;
  /** What each agent can be started with. Absent: a daemon that takes no model. */
  agents?: BacklogAgentTakes[];
  /** It keeps items that no agent or no host was chosen for. Absent: an older daemon, which would start those on Claude, there. */
  takesUnassigned?: boolean;
  /** Files can be attached to an item. Absent: an older daemon, which would add it without them. */
  takesFiles?: boolean;
  /** An item can say what proof it is to bring. Absent: an older daemon, which would leave that out. */
  takesProof?: boolean;
  /** What the host does about plans. Absent: it starts items without one. */
  plans?: BacklogPlans;
  /** The projects with work that is not on main. Absent: a daemon that does not follow branches. */
  branches?: BacklogBranchCount[];
  /** The branches that could not be fetched from their remote more than once in a row. Absent: an older daemon. */
  fetchTroubles?: BacklogFetchTrouble[];
}

export interface BacklogBranchCount { project: string; name: string; notOnMain: number; leftovers: number }

export interface BacklogFetchTrouble { project: string; branch: string; since: number; failures: number; nextAt: number }

function parseFetchTroubles(raw: unknown): BacklogFetchTrouble[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  return raw.flatMap((x) => {
    const [project, branch] = [str(x?.project), str(x?.branch)];
    return project && branch ? [{ project, branch, since: num(x.since, 0), failures: num(x.failures, 0), nextAt: num(x.nextAt, 0) }] : [];
  });
}

function parseBranchCounts(raw: unknown): BacklogBranchCount[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  return raw.flatMap((x) => {
    const project = str(x?.project);
    return project ? [{ project, name: str(x.name) ?? project, notOnMain: num(x.notOnMain, 0), leftovers: num(x.leftovers, 0) }] : [];
  });
}

const STATES: readonly BacklogState[] = ['queued', 'entered', 'ready', 'starting', 'running', 'finished', 'failed'];
const ACTIVITIES: readonly BacklogActivity[] = ['working', 'needs-input', 'ready'];

const str = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);
const num = (v: unknown, fallback: number): number => (typeof v === 'number' && Number.isFinite(v) ? v : fallback);

function parseStart(r: Record<string, unknown>): BacklogStart {
  return { agent: str(r.agent) ?? 'claude', model: str(r.model), effort: str(r.effort) };
}

function parseAgents(raw: unknown): BacklogAgentTakes[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  const names = (v: unknown) => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string' && x !== '') : []);
  return raw.flatMap((x) => {
    const r = (x && typeof x === 'object' ? x : {}) as Record<string, unknown>;
    const agent = str(r.agent);
    return agent ? [{ agent, models: names(r.models), efforts: names(r.efforts), effortInModel: r.effortInModel === true }] : [];
  });
}

const CLOSE_STEPS: readonly BacklogClose['step'][] = ['keptOpen', 'closing', 'closed'];

function parseClose(raw: unknown): BacklogClose | null {
  const r = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>;
  const step = CLOSE_STEPS.find((s) => s === r.step);
  const text = str(r.text);
  return step && text ? { step, text, at: str(r.at) } : null;
}

/** A wire item made safe to hold, or null when it is not one. */
function parseFiles(raw: unknown): { files?: BacklogFile[] } {
  const files = (Array.isArray(raw) ? raw : []).flatMap((f) => (str(f?.name) ? [{ name: str(f.name)!, bytes: num(f.bytes, 0) }] : []));
  return files.length ? { files } : {};
}

export function parseBacklogItem(raw: unknown): BacklogItem | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const id = str(r.id);
  const project = str(r.project);
  if (!id || !project) return null;
  const state = STATES.includes(r.state as BacklogState) ? (r.state as BacklogState) : 'queued';
  const priority = BACKLOG_PRIORITIES.includes(r.priority as BacklogPriority) ? (r.priority as BacklogPriority) : 'normal';
  const prompt = typeof r.prompt === 'string' ? r.prompt : '';
  return {
    id,
    project,
    projectName: str(r.projectName) ?? project,
    ...parseStart(r),
    // Every daemon that cannot leave it open names one.
    agent: str(r.agent),
    unassignedHost: r.unassignedHost === true,
    ...parseFiles(r.files),
    permissionsText: str((r.permissions as { text?: unknown } | null | undefined)?.text),
    prompt,
    title: str(r.title) ?? (prompt.split('\n')[0].slice(0, 60) || id),
    cwd: str(r.cwd),
    priority,
    rank: num(r.rank, 0),
    state,
    reason: str(r.reason),
    waitingFor: str(r.waitingFor),
    waitingText: str(r.waitingText),
    processId: str(r.processId),
    activity: ACTIVITIES.includes(r.activity as BacklogActivity) ? (r.activity as BacklogActivity) : null,
    why: readWhy(r.why) ?? null,
    slot: parseSlot(r.slot),
    notBegun: str((r.notBegun as { text?: unknown } | null | undefined)?.text),
    close: parseClose(r.close),
    canReopen: r.canReopen === true,
    lastMessage: str(r.lastMessage),
    attempts: Math.max(0, Math.trunc(num(r.attempts, 0))),
    createdAt: str(r.createdAt) ?? '',
    startedAt: str(r.startedAt),
    endedAt: str(r.endedAt),
    exitCode: typeof r.exitCode === 'number' ? r.exitCode : null,
    unsolved: r.unsolved === true,
    unclosed: str(r.unclosed),
    settlesBranches: r.settlesBranches === true,
    host: str(r.host),
    ranIn: str(r.ranIn),
    worktree: parseWorktree(r.worktree),
    keptWorktrees: (Array.isArray(r.keptWorktrees) ? r.keptWorktrees : []).map(parseWorktree).filter((w) => w !== null),
    source: parseItemSource(r.source),
    lease: parseLease(r.lease),
    planning: parsePlanning(r.planning)
  };
}

/** Only an http(s) link is ever made clickable. */
export function safeLink(v: unknown): string | null {
  const s = str(v);
  if (!s) return null;
  try {
    const u = new URL(s);
    return u.protocol === 'https:' || u.protocol === 'http:' ? u.href : null;
  } catch {
    return null;
  }
}

function parseItemSource(raw: unknown): BacklogItemSource | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const kind = str(r.kind);
  return kind ? { kind, ref: str(r.ref), url: safeLink(r.url), sourceId: str(r.sourceId) } : null;
}

const LEASE_STATES: readonly BacklogLeaseState[] = ['held', 'lost', 'completed', 'released'];

function parseLease(raw: unknown): BacklogLease | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (!LEASE_STATES.includes(r.state as BacklogLeaseState)) return null;
  return { state: r.state as BacklogLeaseState, expiresAt: str(r.expiresAt), note: str(r.note) };
}

/** Kinds a person or a tool typed in, as opposed to a tracker the item was imported from. */
// 'beaglectl' is bctl's old name, which items queued before the rename still carry.
const LOCAL_SOURCE_KINDS = new Set(['window', 'client', 'bctl', 'beaglectl', 'mcp']);

/** The imported-from badge ("worktrack 019b2…"), or null for an item added here. */
export function sourceBadge(item: Pick<BacklogItem, 'source'>): { kind: string; text: string; url: string | null } | null {
  const s = item.source;
  if (!s || LOCAL_SOURCE_KINDS.has(s.kind)) return null;
  const ref = s.ref ? (s.ref.length > 10 ? `${s.ref.slice(0, 8)}…` : s.ref) : null;
  return { kind: s.kind, text: ref ? `${s.kind} ${ref}` : s.kind, url: s.url };
}

/** What the lease line says: "lease held", "lease lost: …", "completed: done", "released: back to todo". */
export function leaseText(item: Pick<BacklogItem, 'lease'>): string | null {
  const l = item.lease;
  if (!l) return null;
  const head = l.state === 'held' ? 'lease held' : l.state === 'lost' ? 'lease lost' : l.state;
  return l.note ? `${head}: ${l.note}` : head;
}

/** A `backlog.sources` entry made safe to hold, or null. */
export function parseBacklogSource(raw: unknown): BacklogSourceInfo | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const id = str(r.id);
  const kind = str(r.kind);
  const project = str(r.project);
  if (!id || !kind || !project) return null;
  const settings: Record<string, string> = {};
  if (r.settings && typeof r.settings === 'object')
    for (const [k, v] of Object.entries(r.settings as Record<string, unknown>)) if (typeof v === 'string') settings[k] = v;
  const st = (r.status && typeof r.status === 'object' ? r.status : {}) as Record<string, unknown>;
  return {
    id,
    kind,
    project,
    projectName: str(r.projectName) ?? project,
    settings,
    ...parseStart(r),
    rules: (Array.isArray(r.rules) ? r.rules : []).flatMap((x): BacklogTagRule[] => {
      const rule = (x && typeof x === 'object' ? x : {}) as Record<string, unknown>;
      const tag = str(rule.tag);
      return tag ? [{ tag, ...parseStart(rule) }] : [];
    }),
    skipPermissions: r.skipPermissions === true,
    createdAt: str(r.createdAt) ?? '',
    dismissed: Math.max(0, Math.trunc(num(r.dismissed, 0))),
    status: {
      lastPullAt: str(st.lastPullAt),
      lastError: str(st.lastError),
      ready: num(st.ready, 0),
      imported: num(st.imported, 0),
      skipped: num(st.skipped, 0),
      lastSkip: str(st.lastSkip),
      queued: num(st.queued, 0),
      running: num(st.running, 0)
    }
  };
}

export function parseBacklogSourceKinds(raw: unknown): BacklogSourceKind[] {
  if (!Array.isArray(raw)) return [];
  return raw.flatMap((k) => {
    if (!k || typeof k !== 'object') return [];
    const r = k as Record<string, unknown>;
    const kind = str(r.kind);
    if (!kind) return [];
    const settings = (Array.isArray(r.settings) ? r.settings : []).flatMap((s) => {
      const x = (s && typeof s === 'object' ? s : {}) as Record<string, unknown>;
      const name = str(x.name);
      return name ? [{ name, required: x.required === true, help: str(x.help) ?? '' }] : [];
    });
    return [{ kind, settings }];
  });
}

function parseWorktree(raw: unknown): BacklogWorktree | null {
  if (!raw || typeof raw !== 'object') return null;
  const w = raw as Record<string, unknown>;
  const path = str(w.path);
  const branch = str(w.branch);
  return path && branch ? { path, branch, state: str(w.state) } : null;
}

/**
 * "worktree bl/…" while it works there, then what became of it ("worktree kept: 2 unpushed commits"). Those of earlier starts
 * are named by their branch: nothing else leads back to the work in them.
 */
export function worktreeText(item: BacklogItem): string | null {
  const w = item.worktree;
  const now = !w ? null
    : !w.state || w.state === 'active' ? `worktree ${w.branch}`
    : w.state === 'removed' ? 'worktree removed' : `worktree ${w.state}`;
  const earlier = item.keptWorktrees.length > 0 ? `kept from earlier starts: ${item.keptWorktrees.map((k) => k.branch).join(', ')}` : null;
  return [now, earlier].filter(Boolean).join('; ') || null;
}

function parseSlot(raw: unknown): BacklogSlot | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const held = r.held !== false;
  // An older daemon freed only a finished agent's slot, and does not say so.
  return { held, finished: typeof r.finished === 'boolean' ? r.finished : !held, idleSince: str(r.idleSince), text: str(r.text) };
}

/** Not started yet, whatever it still lacks. */
export const isWaiting = (i: Pick<BacklogItem, 'state'>): boolean => i.state === 'queued' || i.state === 'entered' || i.state === 'ready';

/** Whether the item has ended (what "Clear finished" forgets). */
export function isEnded(item: BacklogItem): boolean {
  return item.state === 'finished' || item.state === 'failed';
}

/** `backlog.list`'s / `backlog.state`'s whole-backlog fields, with safe defaults. */
export function parseBacklogChoices(raw: unknown): BacklogChoices | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const time = (v: unknown) => (typeof v === 'string' ? Date.parse(v) || 0 : 0);
  const projects = (Array.isArray(r.projects) ? r.projects : []).flatMap((x): BacklogChoice[] => {
    const c = (x && typeof x === 'object' ? x : {}) as Record<string, unknown>;
    const project = str(c.project);
    const agent = str(c.agent) === null ? null : BACKLOG_AGENTS.find((a) => a === c.agent);
    const priority = BACKLOG_PRIORITIES.find((p) => p === c.priority);
    return project && agent !== undefined && priority ? [{ project, agent, priority, at: time(c.at) }] : [];
  }).sort((a, b) => b.at - a.at);
  const h = (r.host && typeof r.host === 'object' ? r.host : {}) as Record<string, unknown>;
  const host = str(h.host);
  return { projects, host: host ? { host, at: time(h.at) } : null };
}

/** Stands where a host's key does while no host is chosen. */
export const ANY_HOST = '';

/** What an Add form opens with; empty `project` when nothing was ever chosen on the host. */
export interface LastChosen {
  hostKey: string;
  project: string;
  agent: BacklogAgent;
  priority: BacklogPriority;
}

/**
 * The host, project, agent and priority the user last chose. The host is the one this computer's daemon says was last
 * added to, also when it is away now; without that, the host with the latest choice, else the first. `at` pins the host,
 * or host and project, of a form that already knows them. A project `gone` says its host no longer offers (its folder was
 * deleted) is passed over for the one chosen before it. `ANY_HOST`: the project last chosen on any of them.
 */
export function lastChosen(
  hosts: ReadonlyArray<{ hostKey: string; choices?: BacklogChoices }>,
  at: { hostKey?: string; project?: string } = {},
  gone: (hostKey: string, project: string) => boolean = () => false
): LastChosen {
  if (at.hostKey === ANY_HOST) {
    const all = hosts.flatMap((h) => (h.choices?.projects ?? []).map((c) => ({ ...c, hostKey: h.hostKey }))).sort((a, b) => b.at - a.at);
    const project = at.project ?? all.find((c) => !gone(c.hostKey, c.project))?.project ?? '';
    const last = all.find((c) => c.project === project) ?? all[0];
    return { hostKey: ANY_HOST, project, agent: last?.agent ?? 'claude', priority: last?.priority ?? 'normal' };
  }
  const newest = (h: { choices?: BacklogChoices }) => h.choices?.projects[0]?.at ?? 0;
  const hostKey = at.hostKey
    ?? hosts.find((h) => h.hostKey === 'local')?.choices?.host?.host
    ?? [...hosts].sort((a, b) => newest(b) - newest(a))[0]?.hostKey
    ?? 'local';
  const choices = hosts.find((h) => h.hostKey === hostKey)?.choices?.projects ?? [];
  const project = at.project ?? choices.find((c) => !gone(hostKey, c.project))?.project ?? '';
  const last = choices.find((c) => c.project === project) ?? choices[0];
  return { hostKey, project, agent: last?.agent ?? 'claude', priority: last?.priority ?? 'normal' };
}

export function parseBacklogHostState(raw: unknown, prior?: BacklogHostState): BacklogHostState {
  const r = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>;
  const p = (r.paused && typeof r.paused === 'object' ? r.paused : null) as Record<string, unknown> | null;
  const c = (r.capacity && typeof r.capacity === 'object' ? r.capacity : null) as Record<string, unknown> | null;
  const threads = num(r.threads, prior?.threads ?? 0);
  const choices = parseBacklogChoices(r.choices) ?? prior?.choices;
  const agents = parseAgents(r.agents) ?? prior?.agents;
  const takesUnassigned = r.takesUnassigned === true || prior?.takesUnassigned;
  // Said with every list: the session server behind a connection can be replaced by an older one.
  const takesFiles = typeof r.takesFiles === 'boolean' ? r.takesFiles : prior?.takesFiles;
  const takesProof = typeof r.takesProof === 'boolean' ? r.takesProof : prior?.takesProof;
  const settingsProblem = r.settingsProblem === undefined ? prior?.settingsProblem : str(r.settingsProblem);
  const limitOpen = typeof r.limitSet === 'boolean' ? !r.limitSet : prior?.limitOpen;
  const branches = parseBranchCounts(r.branches) ?? prior?.branches;
  const fetchTroubles = parseFetchTroubles(r.fetchTroubles) ?? prior?.fetchTroubles;
  const plans = parsePlans(r.plans) ?? (r.plans === null ? null : prior?.plans);
  return {
    paused: p
      ? { global: p.global === true, projects: Array.isArray(p.projects) ? p.projects.filter((x): x is string => typeof x === 'string') : [] }
      : (prior?.paused ?? { global: false, projects: [] }),
    maxRunning: num(r.maxRunning, prior?.maxRunning ?? 0),
    ...(limitOpen ? { limitOpen } : {}),
    ...(settingsProblem ? { settingsProblem } : {}),
    running: num(r.running, prior?.running ?? 0),
    finishedWaiting: num(r.finishedWaiting, prior?.finishedWaiting ?? 0),
    ...(threads > 0 ? { threads } : {}),
    ...(choices ? { choices } : {}),
    ...(agents ? { agents } : {}),
    ...(takesUnassigned ? { takesUnassigned } : {}),
    ...(takesFiles ? { takesFiles } : {}),
    ...(takesProof ? { takesProof } : {}),
    ...(plans ? { plans } : {}),
    ...(branches ? { branches } : {}),
    ...(fetchTroubles ? { fetchTroubles } : {}),
    capacity: c ? { provider: str(c.provider), state: str(c.state), text: str(c.text) } : (r.capacity === null ? null : (prior?.capacity ?? null))
  };
}

// --- Order --------------------------------------------------------------------------------------

export const PRIORITY_ORDER: Record<BacklogPriority, number> = { urgent: 0, high: 1, normal: 2, low: 3 };

/** The daemon's queue order: priority band (urgent first), then rank ascending; ties by age, then id. */
export function compareBacklog(a: BacklogItem, b: BacklogItem): number {
  return PRIORITY_ORDER[a.priority] - PRIORITY_ORDER[b.priority]
    || a.rank - b.rank
    || a.createdAt.localeCompare(b.createdAt)
    || a.id.localeCompare(b.id);
}

export function orderBacklog(items: readonly BacklogItem[]): BacklogItem[] {
  return [...items].sort(compareBacklog);
}

/** Where a state sits in a project's list: live work first, then the queue, then what ended. */
const PHASE: Record<BacklogState, number> = { starting: 0, running: 0, ready: 1, queued: 1, entered: 2, failed: 3, finished: 4 };

/** A project's rows as shown: running/starting, then what may start next (in its order), entered, failed, finished. */
export function displayOrder(items: readonly BacklogItem[]): BacklogItem[] {
  return [...items].sort((a, b) => PHASE[a.state] - PHASE[b.state] || compareBacklog(a, b));
}

/** What `backlog:reorder` needs to move an item: just above another, whose priority it takes, or to an end of its own priority or another. */
export type ReorderTarget = { beforeId: string } | { position: 'top' | 'bottom'; priority?: BacklogPriority };

/**
 * Moving a queued item one place within its project's queue. Up: above the queued item before it.
 * Down: above the one two below it, or to the bottom when it would become the last. Null when it
 * cannot move that way (not queued, already at that end).
 */
export function moveTarget(sectionItems: readonly BacklogItem[], id: string, direction: 'up' | 'down'): ReorderTarget | null {
  const state = sectionItems.find((i) => i.id === id)?.state;
  if (state !== 'queued' && state !== 'ready' && state !== 'entered') return null;
  const queue = orderBacklog(sectionItems.filter((i) => i.state === state));
  const at = queue.findIndex((i) => i.id === id);
  if (at < 0) return null;
  if (direction === 'up') return at > 0 ? { beforeId: queue[at - 1].id } : null;
  if (at >= queue.length - 1) return null;
  return at + 2 < queue.length ? { beforeId: queue[at + 2].id } : { position: 'bottom' };
}

// --- State in the shared vocabulary -------------------------------------------------------------

/**
 * An item's {@link ActivityState}, or null for one that waits to start: that is not activity — nothing is
 * running, nothing is owed — so it gets a neutral chip, never a ring that would read as "ready" or
 * "stalled". Starting is work; a running item is what its terminal reports; a failed one is
 * disconnected (its reason says why); a finished one is ready (done).
 */
export function backlogActivityState(item: Pick<BacklogItem, 'state' | 'activity'> & Partial<Pick<BacklogItem, 'notBegun'>>): ActivityState | null {
  switch (item.state) {
    case 'queued': case 'entered': case 'ready': return null;
    case 'starting': return 'working';
    case 'failed': return 'disconnected';
    case 'finished': return 'ready';
    case 'running': {
      const now = Date.now();
      return resolveActivityState({
        connected: true,
        busy: item.activity === 'working' && !item.notBegun,
        // Whatever its screen looks like: it stands at a page only the user gets it past.
        blockedOnUser: item.activity === 'needs-input' || !!item.notBegun,
        // The daemon reported it working just now: the ring is about the report, not a silence measure.
        lastActivityAt: now,
        now
      });
    }
  }
}

/** The state word a row leads its meta line with. */
export function backlogStateWord(item: Pick<BacklogItem, 'state' | 'activity'> & Partial<Pick<BacklogItem, 'notBegun'>>): string {
  switch (item.state) {
    case 'queued': return 'queued';
    case 'entered': return 'entered';
    case 'ready': return 'ready to run';
    case 'starting': return 'starting';
    case 'failed': return 'failed';
    case 'finished': return 'finished';
    case 'running':
      if (item.notBegun) return 'not begun';
      return item.activity === 'needs-input' ? 'needs you' : item.activity === 'ready' ? 'idle' : 'running';
  }
}

/**
 * What a row says after its state word: why a queued item waits (the daemon's sentence; a re-queued
 * one's last failure when it gave none), a failure's reason, a finished item's exit code.
 */
export function backlogDetail(item: BacklogItem): string | null {
  switch (item.state) {
    case 'entered':
      return item.planning?.why?.text ?? item.waitingText;
    case 'queued': case 'ready':
      return item.waitingText ?? (item.reason ? `last try: ${item.reason}` : null);
    case 'failed':
      return item.reason ?? 'no reason given';
    case 'finished':
      if (item.unsolved) return 'not solved';
      if (item.unclosed) return item.unclosed;
      if (item.close) return closeText(item.close);
      return item.exitCode === null ? null : `exit ${item.exitCode}`;
    case 'running':
      if (item.notBegun) return item.notBegun;
      // The state word already says "needs you": this says what for.
      if (item.activity === 'needs-input') return backlogAsk(item) ?? idleText(item);
      if (item.unclosed) return item.unclosed;
      if (item.slot?.text) return idleText(item);
      return item.activity ? ACTIVITY_STATE_LABEL[backlogActivityState(item)!] : null;
    case 'starting':
      return null;
  }
}

/** Why its session closed, and when: "closed by itself: … (Dec 21, 14:05)". */
export function closeText(close: BacklogClose, now = Date.now()): string {
  const at = close.step === 'closed' && close.at ? Date.parse(close.at) : NaN;
  return Number.isNaN(at) ? close.text : `${close.text} (${dayTime(at, now)})`;
}

/** What a running item's agent is asking the user; null when it asks nothing, or its host cannot say what. */
export function backlogAsk(item: Pick<BacklogItem, 'state' | 'activity' | 'why'>): string | null {
  return item.state === 'running' && item.activity === 'needs-input' && item.why?.level === 'needs-you'
    ? askText(item.why.detail) : null;
}

/** The daemon's words about an idle agent's slot, and since when: "finished, waiting for you since Dec 21, 14:05". */
export function slotText(slot: BacklogSlot, now = Date.now()): string | null {
  if (!slot.text) return null;
  const at = slot.idleSince ? new Date(slot.idleSince) : null;
  if (!at || Number.isNaN(at.getTime())) return slot.text;
  const when = dayTime(at.getTime(), now);
  return slot.finished ? `${slot.text} since ${when}` : `${slot.text} (idle since ${when})`;
}

/** Why a running item's agent is idle; of a finished one what keeps its terminal open: "finished, stays open: … (idle since Dec 21, 14:05)". */
export function idleText(item: Pick<BacklogItem, 'slot' | 'close'>, now = Date.now()): string | null {
  if (!item.slot) return null;
  return slotText(item.close ? { ...item.slot, finished: false, text: item.close.text } : item.slot, now);
}

/** Whether an item may be retried (the daemon: failed or finished → queued). */
export function canRetry(item: Pick<BacklogItem, 'state'>): boolean {
  return item.state === 'failed' || item.state === 'finished';
}

/** Whether the row can open its terminal. */
export function hasTerminal(item: Pick<BacklogItem, 'state' | 'processId'>): boolean {
  return !!item.processId && (item.state === 'running' || item.state === 'finished');
}
