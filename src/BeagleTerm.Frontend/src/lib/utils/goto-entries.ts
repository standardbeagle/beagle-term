/**
 * The go-to overlay's data: one row per terminal and agent across every desktop, with the state a
 * person decides on ("does this need me?"), a state filter and a text filter.
 *
 * The rows are the rail's own nodes (`rail-nodes.ts`), so an agent started at a shell's prompt has
 * a row here as it has one there. This listed the desktops' processes, and such an agent is not one:
 * a desktop with three agents running read "PowerShell", and searching for one found nothing.
 *
 * Pure on purpose. The caller supplies what the stores know through small lookups, so this is
 * testable without a component tree.
 */
import type { ShellStatus } from '$lib/stores/console.svelte';
import type { Desktop } from '$lib/types/desktop';
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';
import { CONSOLE_NAME } from './console-face';
import { nodeProcessId, type ActivateRef, type LeafStatus, type RailNode } from './rail-nodes';

/**
 * `unverified` is its own state (spec v11 §2.3): the session is very likely still running and the
 * act is Retry, so it is neither "needs you" nor "disconnected". Placed after `disconnected` so the
 * overlay's number keys for the first four states are unchanged.
 */
export type GotoState = 'needs-input' | 'working' | 'idle' | 'disconnected' | 'unverified' | 'exited';

/** The order of the state filters: what needs you first, what is finished last. The rows keep the desktops' order. */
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
  /** The rail's node key: unique across desktops. */
  key: string;
  desktopId: string;
  desktopName: string;
  /** The desktop process this row IS; absent for an agent or program running inside a shell. */
  processId?: string;
  /** What it is called on every surface: the agent's title, the user's name for it, the shell. */
  name: string;
  /** The agent running in it ("Claude Code"); absent for a plain shell or program. */
  agent?: string;
  /** The project it works in. */
  project?: string;
  command: string;
  /** The computer it runs on, this one included. */
  host?: string;
  /** The branch it works on, when that is known. */
  branch?: string;
  state: GotoState;
  /** The program's own one-line status, else the screen line that justified the state. */
  detail?: string;
  /** Where opening it goes, down to the one terminal of a console that holds several. */
  activate: ActivateRef;
  /** The desktop's console: listed first, with its own icon. */
  console?: { link: ShellStatus };
  isForeground: boolean;
  isActiveDesktop: boolean;
}

/** What the stores know of a row beyond its node. */
export interface GotoFacts {
  agent?: string;
  project?: string;
  host?: string;
  branch?: string;
  detail?: string;
  console?: { link: ShellStatus };
}

export interface GotoLookups {
  /** The rail's nodes of a desktop, in its order. */
  nodesOf: (desktopId: string) => readonly RailNode[];
  factsOf: (node: RailNode, desktop: Desktop) => GotoFacts;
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

/** The rail's status in this list's words: one decision (`leafStatus`), so the two cannot disagree. */
const GOTO_STATE_OF: Record<LeafStatus, GotoState> = {
  needs: 'needs-input',
  working: 'working',
  quiet: 'idle',
  done: 'idle',
  failed: 'idle',
  disconnected: 'disconnected',
  lost: 'disconnected',
  unverified: 'unverified',
  exited: 'exited'
};

/** The state as the console's badge draws it (ConsoleIcon). */
export const GOTO_ORB: Record<GotoState, OrbState> = {
  'needs-input': 'needs', working: 'working', idle: 'idle', disconnected: 'off', unverified: 'unv', exited: 'exit'
};

/** Something to go to: a shell, a terminal, an agent. A shell's running command is that shell's row, not its own. */
function isPlace(node: RailNode): boolean {
  switch (node.kind) {
    case 'process':
    case 'agent':
      return true;
    case 'terminal':
      return node.pty;
    case 'task':
      // A task's row stands in for its worker's terminal, which has none of its own.
      return node.worker === 'live';
    default:
      return false;
  }
}

/** One desktop's rows, in the desktop's own order after its console (the desktop overview's cards). */
export function desktopEntries(desktop: Desktop, activeDesktopId: string | null, lookups: GotoLookups): GotoEntry[] {
  const entries = lookups.nodesOf(desktop.id).filter(isPlace).map((node): GotoEntry => {
    const facts = lookups.factsOf(node, desktop);
    const processId = nodeProcessId(node);
    return {
      key: node.key,
      desktopId: desktop.id,
      desktopName: desktop.name,
      ...(processId ? { processId } : {}),
      name: facts.console ? CONSOLE_NAME : node.title,
      command: node.kind === 'process' || node.kind === 'terminal' ? node.detail ?? '' : '',
      state: GOTO_STATE_OF[node.status],
      activate: node.activate,
      ...facts,
      isForeground: processId !== undefined && desktop.foregroundProcessId === processId,
      isActiveDesktop: desktop.id === activeDesktopId
    };
  });
  return [...entries.filter((e) => e.console), ...entries.filter((e) => !e.console)];
}

/** Every desktop's rows, in the desktops' order and each desktop's own: a state marks a row and never moves it. */
export function buildGotoEntries(
  desktops: readonly Desktop[],
  activeDesktopId: string | null,
  lookups: GotoLookups
): GotoEntry[] {
  return desktops.flatMap((d) => desktopEntries(d, activeDesktopId, lookups));
}

/** Who and where, as one line: `Claude Code · beagle-term · devbox · task/a`. Never repeats the row's name. */
export function gotoWhere(e: GotoEntry): string {
  return [e.agent, e.project, e.host, e.branch].filter((part) => !!part && part !== e.name).join(' · ');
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
 * word of `query`, case-insensitively, in what the row says: its name, agent, project, host, branch,
 * desktop, command or detail.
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
    const haystack = [e.desktopName, e.name, e.agent, e.project, e.command, e.host, e.branch, e.detail]
      .filter(Boolean)
      .join('\n')
      .toLowerCase();
    return words.every((w) => haystack.includes(w));
  });
}
