/**
 * The go-to overlay's data: one row per terminal across every desktop, with the state a person
 * decides on ("does this need me?"), a state filter and a text filter.
 *
 * Pure on purpose. The overlay supplies what the stores know through small lookups, so this is
 * testable without a component tree and the cross-host agent list (G3) reuses it unchanged.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { ProcessActivity } from '$lib/stores/process-activity.svelte';
import type { InterruptionReason } from '$lib/stores/interruptions.svelte';
import { isBlockedBy } from './rail-nodes';

/**
 * `unverified` is its own state (spec v11 §2.3): the session is very likely still running and the
 * act is Retry, so it is neither "needs you" nor "disconnected". Placed after `disconnected` so the
 * overlay's number keys for the first four states are unchanged.
 */
export type GotoState = 'needs-input' | 'working' | 'idle' | 'disconnected' | 'unverified' | 'exited';

/** Display and sort order: what needs you first, what is finished last. */
export const GOTO_STATE_ORDER: readonly GotoState[] = [
  'needs-input',
  'working',
  'idle',
  'disconnected',
  'unverified',
  'exited'
];

export const GOTO_STATE_LABEL: Record<GotoState, string> = {
  'needs-input': 'Needs input',
  working: 'Working',
  idle: 'Idle',
  disconnected: 'Disconnected',
  unverified: "Can't verify",
  exited: 'Exited'
};

export interface GotoEntry {
  desktopId: string;
  desktopName: string;
  processId: string;
  name: string;
  command: string;
  /** The host a remote terminal runs on; absent for a local one. */
  host?: string;
  /** The task branch the terminal's directory sits in, when it is inside a task worktree. */
  branch?: string;
  state: GotoState;
  /** The program's own one-line status, else the screen line that justified the state. */
  detail?: string;
  isForeground: boolean;
  isActiveDesktop: boolean;
}

export interface GotoLookups {
  /** The daemon's latest word on a process (keyed as `daemonProcessId ?? id`). */
  activity: (key: string) => ProcessActivity | undefined;
  /** An interruption recorded against a process, if any. */
  interruption: (processId: string) => InterruptionReason | undefined;
  /** The remote host name for a process, or undefined when it is local. */
  host: (process: DesktopProcess) => string | undefined;
  /** The task branch for a process on a desktop, when its directory is inside a task worktree. */
  branch?: (process: DesktopProcess, desktopId: string) => string | undefined;
}

function normPath(p: string): string {
  return p.replace(/\\/g, '/').replace(/\/+$/, '');
}

/**
 * The branch of the task whose worktree contains `cwd`: the deepest worktree wins, so a task
 * nested under another's directory is not mislabelled. Undefined when `cwd` is in no worktree.
 */
export function branchForCwd(
  tasks: readonly { worktreePath: string; branch: string }[],
  cwd: string | undefined
): string | undefined {
  if (!cwd) return undefined;
  const dir = normPath(cwd);
  let best: { len: number; branch: string } | undefined;
  for (const t of tasks) {
    const root = normPath(t.worktreePath);
    if (dir === root || dir.startsWith(root + '/')) {
      if (!best || root.length > best.len) best = { len: root.length, branch: t.branch };
    }
  }
  return best?.branch;
}

/** What a terminal is doing, in the user's terms. Mirrors `DockCard`'s reading of the same facts. */
export function gotoStateOf(
  process: DesktopProcess,
  activity: ProcessActivity | undefined,
  interruption: InterruptionReason | undefined
): GotoState {
  if (process.state === 'exited') return 'exited';
  if (interruption === 'daemon-restarted') return 'disconnected';
  if (interruption === 'unverified') return 'unverified';
  // The rail's predicate, over the same primary facts, so the two lists cannot disagree (§2.3).
  if (isBlockedBy({ activity: activity?.state, interruption })) return 'needs-input';
  if (activity?.state === 'working') return 'working';
  return 'idle';
}

export function buildGotoEntries(
  desktops: readonly Desktop[],
  activeDesktopId: string | null,
  lookups: GotoLookups
): GotoEntry[] {
  const rows: Array<GotoEntry & { order: number }> = [];
  let order = 0;
  for (const d of desktops) {
    for (const p of d.processes) {
      const activity = lookups.activity(p.daemonProcessId ?? p.id);
      const state = gotoStateOf(p, activity, lookups.interruption(p.id));
      rows.push({
        desktopId: d.id,
        desktopName: d.name,
        processId: p.id,
        name: p.name,
        command: p.command,
        host: lookups.host(p),
        branch: lookups.branch?.(p, d.id),
        state,
        detail: activity?.status || activity?.evidence || undefined,
        isForeground: d.foregroundProcessId === p.id,
        isActiveDesktop: d.id === activeDesktopId,
        order: order++
      });
    }
  }
  const rank = (s: GotoState) => GOTO_STATE_ORDER.indexOf(s);
  rows.sort((a, b) => rank(a.state) - rank(b.state) || a.order - b.order);
  return rows.map(({ order: _order, ...entry }) => entry);
}

/**
 * The next terminal that needs input, cycling: the first one after `currentProcessId` in list
 * order, wrapping round, so repeated presses visit each waiting terminal in turn. When the current
 * terminal is the only one waiting there is nowhere else to go, and the answer is undefined.
 */
export function nextNeedingInput(
  entries: readonly GotoEntry[],
  currentProcessId: string | null
): GotoEntry | undefined {
  const waiting = entries.filter((e) => e.state === 'needs-input' && e.processId !== currentProcessId);
  if (waiting.length === 0) return undefined;
  const all = entries.filter((e) => e.state === 'needs-input');
  const at = all.findIndex((e) => e.processId === currentProcessId);
  if (at === -1) return waiting[0];
  for (let i = 1; i <= all.length; i++) {
    const candidate = all[(at + i) % all.length];
    if (candidate.processId !== currentProcessId) return candidate;
  }
  return undefined;
}

/** How many rows are in each state, for the filter chips. Every state is present, zero included. */
export function countByState(entries: readonly GotoEntry[]): Record<GotoState, number> {
  const counts: Record<GotoState, number> = {
    'needs-input': 0,
    working: 0,
    idle: 0,
    disconnected: 0,
    unverified: 0,
    exited: 0
  };
  for (const e of entries) counts[e.state]++;
  return counts;
}

/**
 * Keep rows in `states` (empty means every state) whose text contains every whitespace-separated
 * word of `query`, case-insensitively, in the desktop name, terminal name, command, host or detail.
 */
export function filterGotoEntries(
  entries: readonly GotoEntry[],
  query: string,
  states: ReadonlySet<GotoState> = new Set()
): GotoEntry[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  return entries.filter((e) => {
    if (states.size > 0 && !states.has(e.state)) return false;
    if (words.length === 0) return true;
    const haystack = [e.desktopName, e.name, e.command, e.host ?? '', e.branch ?? '', e.detail ?? '']
      .join('\n')
      .toLowerCase();
    return words.every((w) => haystack.includes(w));
  });
}
