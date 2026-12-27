/**
 * The phone's Terminals view, as a pure projection: EVERY live terminal on every host the page can reach, grouped by
 * host and then by project, each drawn as a card in the app's shared activity vocabulary (`activity-state.ts`).
 *
 * The inbox lists what needs the user; this lists everything, so any terminal — an agent that is done, an idle shell,
 * one with no message — can be opened and typed into. A project the host knows (`project:list`) with no live terminal
 * is listed too, offering "New terminal here".
 */
import { askText } from '$lib/utils/ask-text';
import { compareNames } from '$lib/utils/formats.svelte';
import { ACTIVITY_STATE_LABEL, type ActivityState } from '$lib/utils/activity-state';
import { noStatusWord } from '$lib/utils/activity-why';
import { inBackground, isQuiet, LOCAL_HOST, terminalName, type TerminalActivity } from './inbox-model';

/** A project a host's daemon knows (`project:list`), as the phone holds it. */
export interface HostProject {
  key: string;
  name: string;
  hostKey: string;
  /** The route id requests about it name (null: this computer). */
  via: string | null;
  /** Epoch ms it was last active, 0 when unknown. */
  lastActive: number;
  pinned: boolean;
  /** Whether its daemon says it is worth offering in a list; a daemon from before the rule offers all. */
  offered: boolean;
}

export interface TerminalCard {
  processId: string;
  activity: TerminalActivity;
  state: ActivityState;
  /** The state in words (the shared labels; an idle agent waits for its next prompt, an idle shell is just idle). */
  label: string;
  /** An agent whose state the daemon does not know: its own section, never counted as idle. */
  noStatus: boolean;
  /** What it is called: its title, else the agent, else "Terminal". */
  name: string;
  /** One short line of what it last said or is asking. */
  line: string | null;
  /** Epoch ms it entered this state. */
  since: number;
}

export interface ProjectGroup {
  /** `<hostKey>|<project key>`, or `<hostKey>|` for terminals in no project. */
  id: string;
  key: string | null;
  name: string;
  hostKey: string;
  via: string | null;
  cards: TerminalCard[];
  /** How many of its terminals wait on the user. */
  waiting: number;
}

/** One project on one host, as that host keys it. */
export interface ProjectAt { hostKey: string; key: string; name: string }

/** Its group as the lists have it, else one with nothing running in it, so that its sheet can be opened all the same. */
export function groupAt(hosts: readonly HostGroup[], at: ProjectAt, via: string | null): ProjectGroup {
  const id = `${at.hostKey}|${at.key}`;
  return hosts.find((h) => h.hostKey === at.hostKey)?.projects.find((g) => g.id === id) ?? { ...at, id, via, cards: [], waiting: 0 };
}

export interface HostGroup {
  hostKey: string;
  via: string | null;
  reachable: boolean;
  projects: ProjectGroup[];
}

export interface TerminalsInput {
  activity: readonly TerminalActivity[];
  projects: readonly HostProject[];
  now: number;
  /** Host keys the page cannot reach now: their cards say disconnected. */
  unreachable?: ReadonlySet<string>;
  /** A daemon-side name for a terminal (its desktop's), when there is one. */
  placeName?: (processId: string) => string | null | undefined;
}

/** Projects with no live terminal, per host, offered for "New terminal here": recently active or pinned. */
export const IDLE_PROJECTS_PER_HOST = 8;
export const IDLE_PROJECT_WINDOW_MS = 14 * 24 * 60 * 60 * 1000;

const ORDER: Record<ActivityState, number> = { 'needs-input': 0, stalled: 1, working: 2, ready: 3, disconnected: 4 };

/** A terminal's state in the shared vocabulary. */
export function cardState(a: TerminalActivity, _now: number, reachable = true): ActivityState {
  if (!reachable) return 'disconnected';
  if (a.state === 'needs-input' || (a.state !== 'working' && a.outcome?.kind === 'asked' && !a.attention?.ignored)) return 'needs-input';
  if (a.state === 'working') {
    return isQuiet(a) ? 'stalled' : 'working';
  }
  return 'ready';
}

function cardLabel(a: TerminalActivity, state: ActivityState): string {
  if (state === 'working' && a.background) return 'Working in background';
  if (state === 'ready') {
    if (a.outcome?.kind === 'finished') return 'Finished its turn';
    return a.agent ? 'Waiting for its next prompt' : 'Idle';
  }
  return ACTIVITY_STATE_LABEL[state];
}

export function toCard(a: TerminalActivity, now: number, reachable = true, placeName?: string | null): TerminalCard {
  const state = cardState(a, now, reachable);
  const unknown = reachable && !a.outcome ? noStatusWord(a.agent, a.state, a.why) : null;
  const line = (state === 'needs-input' ? askText(a.evidence) : null) ?? a.outcome?.said ?? askText(a.evidence);
  return {
    processId: a.processId,
    activity: a,
    state,
    label: unknown ?? cardLabel(a, state),
    noStatus: unknown !== null,
    // The daemon's name for it first (docs/design/terminal-names.md): the name the window shows too.
    name: a.name ?? a.title ?? placeName ?? (a.agent || !a.program ? terminalName(a) : a.program),
    line: line?.trim() ? line.trim() : null,
    since: a.outcome && state !== 'working' && state !== 'stalled' ? a.outcome.at : a.since
  };
}

/**
 * The time a daemon gave for how a terminal stands, or null. `since` alone is no such time: without `stateSince` it is when
 * this page first saw the state. Nor is an agent's last output, or anyone's while it works: the daemon sends no frame for
 * output alone, and it prints on.
 */
export function knownTime(a: TerminalActivity): { said: string; at: number } | null {
  const since = (said: string) => (a.stateSince ? { said, at: a.stateSince } : null);
  if (a.state === 'working') return a.turnStartedAt ? { said: 'Working since', at: a.turnStartedAt } : since('Working since');
  if (a.outcome) return { said: a.outcome.kind === 'asked' ? 'Asked' : 'Finished', at: a.outcome.at };
  if (a.state === 'needs-input' || a.waitPutAway) return since('Waiting since');
  const output = !a.agent && a.lastOutputAt ? { said: 'Last output', at: a.lastOutputAt } : null;
  // Nothing read its state: an agent has "No status" on its card too (`noStatusWord`), and a plain shell may have been busy
  // all along, so it is not "idle since" it started.
  if (a.state === 'unknown') return a.agent ? since('No status since') : output;
  return since('Idle since') ?? output;
}

/** Waiting first, then stalled, working and idle; the longest in its state first. */
export function byUrgency(x: TerminalCard, y: TerminalCard): number {
  return ORDER[x.state] - ORDER[y.state] || x.since - y.since || (x.processId < y.processId ? -1 : 1);
}

export function buildTerminalGroups(input: TerminalsInput): HostGroup[] {
  const { now } = input;
  const unreachable = input.unreachable ?? new Set<string>();
  const hosts = new Map<string, HostGroup>();
  const hostOf = (hostKey: string, via: string | null): HostGroup => {
    let h = hosts.get(hostKey);
    if (!h) {
      h = { hostKey, via, reachable: !unreachable.has(hostKey), projects: [] };
      hosts.set(hostKey, h);
    }
    return h;
  };
  const groups = new Map<string, ProjectGroup>();

  for (const a of input.activity) {
    if (inBackground(a)) continue;
    const host = hostOf(a.hostKey, a.via);
    const id = `${a.hostKey}|${a.project?.key ?? ''}`;
    let g = groups.get(id);
    if (!g) {
      g = { id, key: a.project?.key ?? null, name: a.project?.name ?? 'Other terminals', hostKey: a.hostKey, via: a.via, cards: [], waiting: 0 };
      groups.set(id, g);
      host.projects.push(g);
    }
    const card = toCard(a, now, host.reachable, input.placeName?.(a.processId));
    g.cards.push(card);
    if (card.state === 'needs-input') g.waiting++;
  }

  // Projects with nothing running: the host's recent and pinned ones, to start a terminal in.
  const idleByHost = new Map<string, HostProject[]>();
  for (const p of input.projects) {
    if (groups.has(`${p.hostKey}|${p.key}`)) continue;
    if (!p.offered) continue;
    if (!p.pinned && now - p.lastActive > IDLE_PROJECT_WINDOW_MS) continue;
    idleByHost.set(p.hostKey, [...(idleByHost.get(p.hostKey) ?? []), p]);
  }
  for (const [hostKey, list] of idleByHost) {
    list.sort((x, y) => Number(y.pinned) - Number(x.pinned) || y.lastActive - x.lastActive || (x.name < y.name ? -1 : 1));
    const host = hostOf(hostKey, list[0].via);
    for (const p of list.slice(0, IDLE_PROJECTS_PER_HOST)) {
      const g: ProjectGroup = { id: `${hostKey}|${p.key}`, key: p.key, name: p.name, hostKey, via: p.via, cards: [], waiting: 0 };
      groups.set(g.id, g);
      host.projects.push(g);
    }
  }

  for (const h of hosts.values()) {
    for (const g of h.projects) g.cards.sort(byUrgency);
    // Projects with a terminal waiting first; then ones with live terminals by their most urgent; then empty ones;
    // "Other terminals" (no project) after the projects that have terminals.
    const rank = (g: ProjectGroup) => (g.waiting ? 0 : g.cards.length ? (g.key ? 1 : 2) : 3);
    h.projects.sort((x, y) => {
      const r = rank(x) - rank(y);
      if (r) return r;
      if (x.cards.length && y.cards.length) return byUrgency(x.cards[0], y.cards[0]);
      return compareNames(x.name, y.name);
    });
  }
  // This computer first, then hosts with a terminal waiting, then by name.
  return [...hosts.values()].sort((x, y) => {
    if (x.hostKey === LOCAL_HOST || y.hostKey === LOCAL_HOST) return x.hostKey === LOCAL_HOST ? -1 : 1;
    const wx = x.projects.some((g) => g.waiting) ? 0 : 1;
    const wy = y.projects.some((g) => g.waiting) ? 0 : 1;
    return wx - wy || compareNames(x.hostKey, y.hostKey);
  });
}

/** `project:list`'s projects for one host, as the phone holds them. */
export function parseProjects(raw: unknown, hostKey: string, via: string | null): HostProject[] {
  const list = raw && typeof raw === 'object' ? (raw as { projects?: unknown }).projects : undefined;
  if (!Array.isArray(list)) return [];
  const out: HostProject[] = [];
  for (const p of list) {
    const parsed = parseProject(p, hostKey, via);
    if (parsed) out.push(parsed);
  }
  return out;
}

export function parseProject(raw: unknown, hostKey: string, via: string | null): HostProject | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.key !== 'string' || !r.key) return null;
  const t = typeof r.lastActive === 'string' ? Date.parse(r.lastActive) : NaN;
  return {
    key: r.key,
    name: typeof r.name === 'string' && r.name ? r.name : r.key,
    hostKey,
    via,
    lastActive: Number.isFinite(t) ? t : 0,
    pinned: r.pinned === true,
    offered: r.offered !== false
  };
}
