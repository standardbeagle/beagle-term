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
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';

export type BacklogAgent = 'claude' | 'agy';
export type BacklogPriority = 'urgent' | 'high' | 'normal' | 'low';
/** `entered` and `ready` on a host that plans its items first; `queued` on one that starts them without a plan. */
export type BacklogState = 'queued' | 'entered' | 'ready' | 'starting' | 'running' | 'finished' | 'failed';
export type BacklogActivity = 'working' | 'needs-input' | 'ready';

export const BACKLOG_AGENTS: readonly BacklogAgent[] = ['claude', 'agy'];
export const BACKLOG_PRIORITIES: readonly BacklogPriority[] = ['urgent', 'high', 'normal', 'low'];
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

export interface BacklogItem {
  id: string;
  /** The daemon's project key (`origin:…`, `repo:…`, `folder:…`). */
  project: string;
  projectName: string;
  agent: BacklogAgent | string;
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
  attempts: number;
  createdAt: string;
  startedAt: string | null;
  endedAt: string | null;
  exitCode: number | null;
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
export interface BacklogSourceInfo {
  id: string;
  kind: string;
  project: string;
  projectName: string;
  settings: Record<string, string>;
  agent: string;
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
  /** `active`, `removed`, or `kept: …` (it holds uncommitted or unpushed work). */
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
  agent: BacklogAgent;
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
  running: number;
  /** Running items whose agent is done and no longer counts: their terminals wait for the user. */
  finishedWaiting: number;
  /** Threads of `/claude` chats among `running`: they share the limit. Absent: none, or an older daemon. */
  threads?: number;
  capacity: BacklogCapacity | null;
  /** What the host does about plans. Absent: it starts items without one. */
  plans?: BacklogPlans;
}

const STATES: readonly BacklogState[] = ['queued', 'entered', 'ready', 'starting', 'running', 'finished', 'failed'];
const ACTIVITIES: readonly BacklogActivity[] = ['working', 'needs-input', 'ready'];

const str = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);
const num = (v: unknown, fallback: number): number => (typeof v === 'number' && Number.isFinite(v) ? v : fallback);

/** A wire item made safe to hold, or null when it is not one. */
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
    agent: str(r.agent) ?? 'claude',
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
    attempts: Math.max(0, Math.trunc(num(r.attempts, 0))),
    createdAt: str(r.createdAt) ?? '',
    startedAt: str(r.startedAt),
    endedAt: str(r.endedAt),
    exitCode: typeof r.exitCode === 'number' ? r.exitCode : null,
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
    agent: str(r.agent) ?? 'claude',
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

/** A source's one-line status: its error, else "3 ready · 1 queued · 1 running". */
export function sourceStatusText(s: BacklogSourceInfo): string {
  if (s.status.lastError) return s.status.lastError;
  if (!s.status.lastPullAt) return 'not pulled yet';
  const parts = [`${s.status.ready} ready`];
  if (s.status.queued) parts.push(`${s.status.queued} queued`);
  if (s.status.running) parts.push(`${s.status.running} running`);
  if (s.status.skipped) parts.push(`${s.status.skipped} skipped`);
  return parts.join(' · ');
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
    const agent = BACKLOG_AGENTS.find((a) => a === c.agent);
    const priority = BACKLOG_PRIORITIES.find((p) => p === c.priority);
    return project && agent && priority ? [{ project, agent, priority, at: time(c.at) }] : [];
  }).sort((a, b) => b.at - a.at);
  const h = (r.host && typeof r.host === 'object' ? r.host : {}) as Record<string, unknown>;
  const host = str(h.host);
  return { projects, host: host ? { host, at: time(h.at) } : null };
}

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
 * or host and project, of a form that already knows them.
 */
export function lastChosen(
  hosts: ReadonlyArray<{ hostKey: string; choices?: BacklogChoices }>,
  at: { hostKey?: string; project?: string } = {}
): LastChosen {
  const newest = (h: { choices?: BacklogChoices }) => h.choices?.projects[0]?.at ?? 0;
  const hostKey = at.hostKey
    ?? hosts.find((h) => h.hostKey === 'local')?.choices?.host?.host
    ?? [...hosts].sort((a, b) => newest(b) - newest(a))[0]?.hostKey
    ?? 'local';
  const choices = hosts.find((h) => h.hostKey === hostKey)?.choices?.projects ?? [];
  const project = at.project ?? choices[0]?.project ?? '';
  const last = choices.find((c) => c.project === project) ?? choices[0];
  return { hostKey, project, agent: last?.agent ?? 'claude', priority: last?.priority ?? 'normal' };
}

export function parseBacklogHostState(raw: unknown, prior?: BacklogHostState): BacklogHostState {
  const r = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>;
  const p = (r.paused && typeof r.paused === 'object' ? r.paused : null) as Record<string, unknown> | null;
  const c = (r.capacity && typeof r.capacity === 'object' ? r.capacity : null) as Record<string, unknown> | null;
  const threads = num(r.threads, prior?.threads ?? 0);
  const choices = parseBacklogChoices(r.choices) ?? prior?.choices;
  const plans = parsePlans(r.plans) ?? (r.plans === null ? null : prior?.plans);
  return {
    paused: p
      ? { global: p.global === true, projects: Array.isArray(p.projects) ? p.projects.filter((x): x is string => typeof x === 'string') : [] }
      : (prior?.paused ?? { global: false, projects: [] }),
    maxRunning: num(r.maxRunning, prior?.maxRunning ?? 0),
    running: num(r.running, prior?.running ?? 0),
    finishedWaiting: num(r.finishedWaiting, prior?.finishedWaiting ?? 0),
    ...(threads > 0 ? { threads } : {}),
    ...(choices ? { choices } : {}),
    ...(plans ? { plans } : {}),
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

export interface BacklogSection {
  /** Unique in the window: host + the daemon's project key. */
  key: string;
  hostKey: string;
  project: string;
  name: string;
  paused: boolean;
  items: BacklogItem[];
  queued: number;
  running: number;
}

/**
 * One section per project that has items, each in display order. Sections are ordered by the
 * most urgent queued item they hold, then by name — the project whose next start is soonest leads.
 * `nameOf` lets the caller prefer the project registry's name for a key.
 */
export function groupByProject(
  hostKey: string,
  items: readonly BacklogItem[],
  pausedProjects: readonly string[] = [],
  nameOf: (project: string) => string | undefined = () => undefined
): BacklogSection[] {
  const by = new Map<string, BacklogItem[]>();
  for (const item of items) {
    const list = by.get(item.project);
    if (list) list.push(item);
    else by.set(item.project, [item]);
  }
  const sections = [...by.entries()].map(([project, list]): BacklogSection => {
    const ordered = displayOrder(list);
    return {
      key: `${hostKey}|${project}`,
      hostKey,
      project,
      name: nameOf(project) ?? ordered[0].projectName,
      paused: pausedProjects.includes(project),
      items: ordered,
      queued: list.filter(isWaiting).length,
      running: list.filter((i) => (i.state === 'running' && i.slot?.held !== false) || i.state === 'starting').length
    };
  });
  const lead = (s: BacklogSection) => s.items.find((i) => isWaiting(i) || i.state === 'running' || i.state === 'starting');
  return sections.sort((a, b) => {
    const la = lead(a), lb = lead(b);
    if (la && lb) {
      const c = compareBacklog(la, lb);
      if (c !== 0) return c;
    } else if (la || lb) return la ? -1 : 1;
    return a.name.localeCompare(b.name);
  });
}

/** What `backlog:reorder` needs to move an item: just above another, or to the bottom. */
export type ReorderTarget = { beforeId: string } | { position: 'top' | 'bottom' };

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
export function backlogActivityState(item: Pick<BacklogItem, 'state' | 'activity'>): ActivityState | null {
  switch (item.state) {
    case 'queued': case 'entered': case 'ready': return null;
    case 'starting': return 'working';
    case 'failed': return 'disconnected';
    case 'finished': return 'ready';
    case 'running': {
      const now = Date.now();
      return resolveActivityState({
        connected: true,
        busy: item.activity === 'working',
        blockedOnUser: item.activity === 'needs-input',
        // The daemon reported it working just now: the ring is about the report, not a silence measure.
        lastActivityAt: now,
        now
      });
    }
  }
}

/** The rail's orb for an item (StateOrb), or null for a queued one (it shows a chip). */
export function backlogOrb(item: Pick<BacklogItem, 'state' | 'activity'> & Partial<Pick<BacklogItem, 'slot'>>): OrbState | null {
  switch (item.state) {
    case 'queued': case 'entered': case 'ready': return null;
    case 'starting': return 'working';
    case 'failed': return 'fail';
    case 'finished': return 'done';
    case 'running':
      if (item.slot?.finished) return 'done';
      return item.activity === 'needs-input' ? 'needs' : item.activity === 'working' ? 'working' : 'running';
  }
}

export const PRIORITY_LABEL: Record<BacklogPriority, string> = { urgent: 'Urgent', high: 'High', normal: 'Normal', low: 'Low' };

/** The state word a row leads its meta line with. */
export function backlogStateWord(item: Pick<BacklogItem, 'state' | 'activity'>): string {
  switch (item.state) {
    case 'queued': return 'queued';
    case 'entered': return 'entered';
    case 'ready': return 'ready to run';
    case 'starting': return 'starting';
    case 'failed': return 'failed';
    case 'finished': return 'finished';
    case 'running':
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
      return item.exitCode === null ? null : `exit ${item.exitCode}`;
    case 'running':
      // The state word already says "needs you": this says what for.
      if (item.activity === 'needs-input') return backlogAsk(item) ?? (item.slot ? slotText(item.slot) : null);
      if (item.slot?.text) return slotText(item.slot);
      return item.activity ? ACTIVITY_STATE_LABEL[backlogActivityState(item)!] : null;
    case 'starting':
      return null;
  }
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

/** "2 attempts" — only once it has been tried more than once; a first try says nothing. */
export function attemptsText(attempts: number): string | null {
  return attempts > 1 ? `${attempts} attempts` : null;
}

/** The row's accessible name: title, priority, state, detail, attempts. */
export function backlogItemLabel(item: BacklogItem): string {
  return [item.title, `${PRIORITY_LABEL[item.priority]} priority`, item.agent, backlogStateWord(item), backlogDetail(item), worktreeText(item), attemptsText(item.attempts),
    sourceBadge(item)?.text, leaseText(item)]
    .filter(Boolean).join(', ');
}

/** "running 2 of 3": the host's line under its header. A max of 0 means the daemon gave none. */
export function runningText(s: Pick<BacklogHostState, 'running' | 'maxRunning'> & Partial<Pick<BacklogHostState, 'finishedWaiting' | 'threads'>>): string {
  const count = s.maxRunning > 0 ? `running ${s.running} of ${s.maxRunning}` : `running ${s.running}`;
  const running = s.threads ? `${count} (${s.threads} in chat threads)` : count;
  return s.finishedWaiting ? `${running} · ${s.finishedWaiting} waiting for you` : running;
}

/** Whether an item may be retried (the daemon: failed or finished → queued). */
export function canRetry(item: Pick<BacklogItem, 'state'>): boolean {
  return item.state === 'failed' || item.state === 'finished';
}

/** Whether the row can open its terminal. */
export function hasTerminal(item: Pick<BacklogItem, 'state' | 'processId'>): boolean {
  return !!item.processId && (item.state === 'running' || item.state === 'finished');
}
