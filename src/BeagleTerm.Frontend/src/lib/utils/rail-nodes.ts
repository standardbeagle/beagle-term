/**
 * The rail's node model (spec v11 §2.3, §2.4). Pure: a desktop's children are built here from its
 * cells and per-id facts, and every predicate the rail, the Go-to list and the dock cards share is
 * defined here once, over primitive facts, so callers with no node can ask the same question.
 *
 * What a desktop's children are, in position order (rows are never re-sorted by state, §4.1):
 *   each process in the desktop's order, followed by what it owns — its live command turns and
 *   inline terminals, its agent chats, its tasks — then the chats and tasks whose owner is not
 *   on the desktop (a chat with no owner is a child of the desktop itself).
 *
 * One fact, one row:
 *   - a PTY tile IS its terminal: its turn is folded into the tile's row, never listed beside it;
 *   - a task with a live worker shows the worker's state; the worker's terminal is not listed twice;
 *   - an interruption overrides the status of the node it is about (by session id, else by owner
 *     process) — there is no casualty node.
 */
import type { Quiet } from './activity-state';
import { acpCallerId } from './chat-caller';
import { hostLabelOf, sameComputer } from './host-name';
import type { DaemonActivity } from '$lib/stores/process-activity.svelte';
import type { InterruptionReason } from '$lib/stores/interruptions.svelte';
import type {
  HostCell,
  InterruptionCellEntry,
  InterruptionsCell,
  StructureCell,
  TasksCell
} from '$lib/stores/rail-cells';
import type { DesktopCloseSummary } from '$lib/stores/desktop-shared';
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';

// --- State -------------------------------------------------------------------------------------

export type LeafStatus =
  | 'disconnected'
  | 'needs'
  | 'working'
  | 'quiet'
  | 'done'
  | 'failed'
  | 'exited'
  | 'lost'
  | 'unverified';

/** Primary facts only: the predicate is defined over these so a caller with no node can use it. */
export interface BlockFacts {
  /** The daemon found an agent CLI in the terminal. */
  agent?: boolean;
  chatBlockedOnUser?: boolean;
  activity?: DaemonActivity;
  interruption?: InterruptionReason;
}

/** Blocked on the user: a chat's question, a terminal asking, or a session held in another window. */
export function isBlockedBy(f: BlockFacts): boolean {
  return !!f.chatBlockedOnUser || f.activity === 'needs-input' || f.interruption === 'held-elsewhere';
}

export function isBlockedNode(n: RailNode): boolean {
  return isBlockedBy(n.facts);
}

// --- Nodes -------------------------------------------------------------------------------------

/** Section 6: filled in by the Projects phase. */
export interface ProjectRef {
  repoPath: string | null;
}

/** Where opening a node goes. Data only: the rail performs it. */
export type ActivateRef =
  /** `executionId`: the block of that console whose terminal is meant; a console can hold several. */
  | { to: 'process'; desktopId: string; processId: string; executionId?: string }
  | { to: 'chat'; desktopId: string; provider: AgentProvider; slotId: string; ownerProcessId: string | null }
  | { to: 'task'; desktopId: string; taskId: string; ownerProcessId: string };

/** What the keyboard goes to after `ref` was opened: the terminal it names, else what is in front. */
export function workFocusOf(ref: ActivateRef | null | undefined): { executionId?: string } {
  return ref?.to === 'process' && ref.executionId ? { executionId: ref.executionId } : {};
}

export type AgentProvider = 'claude' | 'acp' | 'copilot';

export interface RailNodeBase {
  key: string;
  desktopId: string;
  hostKey: string | null;
  /** The host's label when it differs from the desktop's own host (§4.1); null otherwise. */
  hostLabel: string | null;
  title: string;
  detail?: string;
  status: LeafStatus;
  /** The facts `status` was decided from, so `isBlockedNode` asks the same question as its callers. */
  facts: BlockFacts;
  /** The interruption that overrides this node, if any. */
  interruption?: InterruptionReason;
  blockedSince?: number;
  /**
   * A working terminal the daemon says has gone quiet (`ActivityQuiet.cs`): its last sign of life. Carried on the node
   * so the desktop row can count it (`N quiet`, Decision 7) from the same fact the row's own orb is drawn from. Absent
   * when it is not quiet, and on an agent chat (whose silence is judged in this page, against the clock: `quietOf`).
   */
  quiet?: Quiet;
  startedAt?: number;
  project: ProjectRef;
  activate: ActivateRef;
}

export type RailNode =
  | (RailNodeBase & {
      kind: 'process';
      processId: string;
      tile: boolean;
      /** The desktop's console: it is titled "Console" and wears its own icon. */
      console?: true;
      /** "last command failed · exit 1" until the next command starts (`turnIndex.lastOutcome`). */
      lastFailure?: { exit?: number; reason: string };
      /** The process's activity id, for the leaf's own telemetry read. */
      activityId: string;
    })
  | (RailNodeBase & { kind: 'terminal'; executionId: string; ownerProcessId: string; pty: boolean; activityId: string | null })
  | (RailNodeBase & {
      kind: 'agent'; threadKey: string; slotId: string; provider: AgentProvider; ownerProcessId: string | null;
      /** The desktop process that IS this chat (an agent process, 90a4a139), when it has one. */
      processId?: string;
      /** What it is asking right now, for a clear to name; absent when it asks nothing. */
      askKey?: string;
      /** Who its agent posts as, while it waits for the answer to its own card and for nothing else: that card is the question. */
      cardAskerId?: string;
    })
  | (RailNodeBase & { kind: 'task'; taskId: string; worker: 'none' | 'live' | 'ended' | 'unknown'; changed?: number;
      /** The daemon id of the terminal its worker runs in, while it runs: what the row's state is about. */
      workerActivityId?: string })
  | (RailNodeBase & { kind: 'panel'; panelId: string; repoPath: string });

export type RailNodeKind = RailNode['kind'];

// --- Builder input -----------------------------------------------------------------------------

/** A live turn, as `turnIndex.forDesktop` holds it. */
export interface TurnFacts {
  workKey?: string;
  executionId?: string;
  processId: string;
  command: string;
  startedAt: number;
  pty: boolean;
  backgrounded?: boolean;
}

/** An open agent chat, as its slot and session report it. */
export interface ChatFacts {
  slotId: string;
  provider: AgentProvider;
  title: string;
  ownerProcessId: string | null;
  /** The chat's own desktop process (`type: 'agent'`); null for a chat that is not one. */
  processId?: string | null;
  sessionId: string | null;
  connected: boolean;
  processing: boolean;
  blockedOnUser: boolean;
  askKey?: string | null;
  /** What it waits for is the answer to a card its agent posted, and nothing else. */
  waitsOnCard?: boolean;
  blockedSince?: number;
}

export interface DesktopNodeInput {
  desktopId: string;
  structure: StructureCell | undefined;
  tasks: TasksCell | undefined;
  interruptions: InterruptionsCell | undefined;
  turns: readonly TurnFacts[];
  chats: readonly ChatFacts[];
  hostOf(key: string): HostCell | undefined;
  activityOf(activityId: string): { state: DaemonActivity; since: number; quiet?: Quiet | null; agent?: string } | undefined;
  lastFailureOf(processId: string): { exit?: number; reason: string } | undefined;
  /**
   * What the daemon calls a terminal (`TerminalNaming`, docs/design/terminal-names.md), by daemon process id: the
   * title of a terminal's node, so the rail and the Inbox name it as every other surface does. Absent → the old names.
   */
  nameOf?(activityId: string): string | undefined;
}

const PTY_KEY = 'pty:';

function daemonIdOfWorkKey(workKey: string | undefined): string | null {
  return workKey?.startsWith(PTY_KEY) ? workKey.slice(PTY_KEY.length) : null;
}

function hostDown(host: HostCell | undefined): boolean {
  return host?.state === 'disconnected' || host?.state === 'failed' || host?.state === 'reconnecting';
}

/** The most actionable reason among several: held-elsewhere and unverified offer an act, a restart does not. */
function pickReason(found: InterruptionReason | undefined, next: InterruptionReason): InterruptionReason {
  return found === undefined || found === 'daemon-restarted' ? next : found;
}

/** The interruption about any of these sessions. */
function bySession(items: readonly InterruptionCellEntry[], sessionIds: readonly (string | null | undefined)[]): InterruptionReason | undefined {
  const ids = sessionIds.filter((s): s is string => !!s);
  if (ids.length === 0) return undefined;
  let found: InterruptionReason | undefined;
  for (const i of items) if (i.sessionIds.some((s) => ids.includes(s))) found = pickReason(found, i.reason);
  return found;
}

/** The interruption filed against an owner process (used only for records no node claimed by session). */
function byOwner(items: readonly InterruptionCellEntry[], ownerProcessId: string): InterruptionReason | undefined {
  let found: InterruptionReason | undefined;
  for (const i of items) if (i.ownerProcessId === ownerProcessId) found = pickReason(found, i.reason);
  return found;
}

/**
 * Leaf priority is `resolveActivityState`'s: disconnected > blocked > busy. An interruption
 * replaces the activity it would otherwise read: a session lost to a restart is not "working".
 */
export function leafStatus(f: {
  exited?: boolean;
  disconnected?: boolean;
  interruption?: InterruptionReason;
  facts: BlockFacts;
  busy?: boolean;
}): LeafStatus {
  if (f.exited) return 'exited';
  if (f.disconnected) return 'disconnected';
  if (f.interruption === 'daemon-restarted') return 'lost';
  if (f.interruption === 'daemon-stopped') return 'disconnected';
  if (f.interruption === 'unverified') return 'unverified';
  if (isBlockedBy(f.facts)) return 'needs';
  if (f.busy || f.facts.activity === 'working') return 'working';
  return 'quiet';
}

/**
 * Builds one desktop's children. Identity-preserving: a node equal to the one `prev` holds under
 * its key is returned as THAT object, so a keyed `{#each}` does not re-render it for a sibling's
 * change. `prev` is replaced by the caller with the returned cache.
 */
export function buildDesktopNodes(
  input: DesktopNodeInput,
  prev: ReadonlyMap<string, RailNode> = new Map()
): { nodes: RailNode[]; cache: Map<string, RailNode> } {
  const { desktopId, structure } = input;
  const out: RailNode[] = [];
  const cache = new Map<string, RailNode>();
  if (!structure) return { nodes: out, cache };

  const interruptions = input.interruptions?.items ?? [];
  const processes = structure.processes;
  const processIds = new Set(processes.map((p) => p.id));
  // §4.1: a child carries its host only when it is not on the desktop's home machine (the daemon's stored fact,
  // Decision 3), which its row already names. A desktop on one computer (under any number of keys for it) shows none,
  // and a desktop that also holds a terminal on another computer names that one row's host, never every row's.
  const home = structure.homeHostKey ?? processes[0]?.hostKey ?? 'local';
  const labelOf = (key: string, label: string | null): string | null =>
    sameComputer(key, home) ? null : hostLabelOf(key, label);
  const hostLabelByKey = new Map(processes.map((p) => [p.hostKey, p.hostLabel]));

  const turnsByWorkKey = new Map<string, TurnFacts>();
  for (const t of input.turns) if (t.workKey) turnsByWorkKey.set(t.workKey, t);
  const tiles = new Set(processes.filter((p) => p.tile).map((p) => p.id));
  const tasks = input.tasks?.tasks ?? [];
  // The worker of a task with a live turn is shown on the task's row, not again as a terminal.
  const liveWorkerKeys = new Set(tasks.map((t) => t.workerKey).filter((k): k is string => !!k && turnsByWorkKey.has(k)));

  const push = (node: RailNode) => {
    const held = prev.get(node.key);
    const kept = held && sameNode(held, node) ? held : node;
    cache.set(kept.key, kept);
    out.push(kept);
  };

  const terminalOf = (t: TurnFacts, ownerHostKey: string): RailNode => {
    const daemonId = daemonIdOfWorkKey(t.workKey);
    const activity = daemonId ? input.activityOf(daemonId) : undefined;
    const interruption = bySession(interruptions, [daemonId]);
    const facts: BlockFacts = { activity: activity?.state, interruption, ...(activity?.agent ? { agent: true } : {}) };
    const status = leafStatus({
      disconnected: hostDown(input.hostOf(ownerHostKey)),
      interruption,
      facts,
      // A command turn is working until it ends; an inline PTY is as busy as its program says.
      busy: !t.pty
    });
    return {
      kind: 'terminal',
      key: `terminal:${t.workKey ?? t.executionId ?? t.processId + ':' + t.startedAt}`,
      desktopId,
      hostKey: ownerHostKey,
      hostLabel: labelOf(ownerHostKey, hostLabelByKey.get(ownerHostKey) ?? null),
      // The daemon's name for the terminal; the turn's command line only when the daemon has not named it.
      title: (daemonId ? input.nameOf?.(daemonId) : undefined) || t.command,
      ...(daemonId && input.nameOf?.(daemonId) && t.command ? { detail: t.command } : {}),
      status,
      facts,
      ...(interruption ? { interruption } : {}),
      ...(status === 'needs' && activity ? { blockedSince: activity.since } : {}),
      ...(status === 'working' && activity?.quiet ? { quiet: activity.quiet } : {}),
      startedAt: t.startedAt,
      project: { repoPath: null },
      activate: { to: 'process', desktopId, processId: t.processId, ...(t.pty && t.executionId ? { executionId: t.executionId } : {}) },
      executionId: t.executionId ?? '',
      ownerProcessId: t.processId,
      pty: t.pty,
      activityId: daemonId
    };
  };

  const chatOf = (c: ChatFacts, hostKey: string | null): RailNode => {
    const interruption = bySession(interruptions, [c.sessionId]);
    const facts: BlockFacts = { chatBlockedOnUser: c.blockedOnUser, interruption };
    const status = leafStatus({ disconnected: !c.connected, interruption, facts, busy: c.processing });
    return {
      kind: 'agent',
      key: `agent:${c.slotId}`,
      desktopId,
      hostKey,
      hostLabel: hostKey ? labelOf(hostKey, hostLabelByKey.get(hostKey) ?? null) : null,
      title: c.title,
      detail: PROVIDER_NAME[c.provider],
      status,
      facts,
      ...(interruption ? { interruption } : {}),
      ...(status === 'needs' && c.blockedSince ? { blockedSince: c.blockedSince } : {}),
      project: { repoPath: null },
      activate: { to: 'chat', desktopId, provider: c.provider, slotId: c.slotId, ownerProcessId: c.ownerProcessId },
      threadKey: `${c.provider}:${c.sessionId ?? c.slotId}`,
      slotId: c.slotId,
      provider: c.provider,
      ownerProcessId: c.ownerProcessId,
      ...(c.processId ? { processId: c.processId } : {}),
      ...(c.blockedOnUser && c.askKey ? { askKey: c.askKey } : {}),
      ...(c.waitsOnCard && c.provider === 'acp' && c.sessionId ? { cardAskerId: acpCallerId(c.sessionId) } : {})
    };
  };

  const taskOf = (t: TasksCell['tasks'][number]): RailNode => {
    const live = t.workerKey ? turnsByWorkKey.get(t.workerKey) : undefined;
    const worker = !t.workerKey ? 'none' : live ? 'live' : t.workerSeen ? 'ended' : 'unknown';
    const workerNode = live ? terminalOf(live, t.hostKey) : undefined;
    const facts = workerNode?.facts ?? {};
    const status = workerNode?.status ?? leafStatus({ disconnected: hostDown(input.hostOf(t.hostKey)), facts });
    return {
      kind: 'task',
      key: `task:${t.id}`,
      desktopId,
      hostKey: t.hostKey,
      hostLabel: labelOf(t.hostKey, hostLabelByKey.get(t.hostKey) ?? null),
      title: t.title,
      detail: t.branch,
      status,
      facts,
      ...(workerNode?.interruption ? { interruption: workerNode.interruption } : {}),
      ...(workerNode?.blockedSince ? { blockedSince: workerNode.blockedSince } : {}),
      ...(live ? { startedAt: live.startedAt } : {}),
      project: { repoPath: null },
      activate: { to: 'task', desktopId, taskId: t.id, ownerProcessId: t.ownerProcessId },
      taskId: t.id,
      worker,
      ...(t.changed > 0 ? { changed: t.changed } : {}),
      ...(workerNode?.kind === 'terminal' && workerNode.activityId ? { workerActivityId: workerNode.activityId } : {})
    };
  };

  // An interruption about a session some node shows is that node's; only the rest fall back to
  // their owner process (a lost inline terminal has no live turn, so its shell carries it).
  const shownSessions = new Set<string>();
  for (const t of input.turns) {
    const d = daemonIdOfWorkKey(t.workKey);
    if (d) shownSessions.add(d);
  }
  for (const c of input.chats) if (c.sessionId) shownSessions.add(c.sessionId);
  for (const p of processes) if (p.tile && p.daemonProcessId) shownSessions.add(p.daemonProcessId);
  const unclaimed = interruptions.filter((i) => !i.sessionIds.some((s) => shownSessions.has(s)));

  const chatsByOwner = new Map<string | null, ChatFacts[]>();
  for (const c of input.chats) {
    const owner = c.ownerProcessId && processIds.has(c.ownerProcessId) ? c.ownerProcessId : null;
    chatsByOwner.set(owner, [...(chatsByOwner.get(owner) ?? []), c]);
  }
  const tasksByOwner = new Map<string | null, TasksCell['tasks']>();
  for (const t of tasks) {
    const owner = processIds.has(t.ownerProcessId) ? t.ownerProcessId : null;
    tasksByOwner.set(owner, [...(tasksByOwner.get(owner) ?? []), t]);
  }

  for (const p of processes) {
    const tileTurn = p.tile && p.daemonProcessId ? turnsByWorkKey.get(PTY_KEY + p.daemonProcessId) : undefined;
    const tileIsWorker = !!tileTurn?.workKey && liveWorkerKeys.has(tileTurn.workKey);
    if (!tileIsWorker) {
      const activity = input.activityOf(p.activityId);
      const interruption = (p.tile ? bySession(interruptions, [p.daemonProcessId]) : undefined)
        ?? byOwner(unclaimed, p.id);
      // Without a word from the daemon a terminal counts as running; one that waits for its Start is not.
      const facts: BlockFacts = { activity: activity?.state ?? (p.waiting ? 'idle' : undefined), interruption, ...(activity?.agent ? { agent: true } : {}) };
      const status = leafStatus({
        exited: p.state === 'exited',
        disconnected: hostDown(input.hostOf(p.hostKey)),
        interruption,
        facts
      });
      const lastFailure = p.tile ? undefined : input.lastFailureOf(p.id);
      push({
        kind: 'process',
        key: `process:${p.id}`,
        desktopId,
        hostKey: p.hostKey,
        hostLabel: labelOf(p.hostKey, p.hostLabel),
        title: (p.tile && p.daemonProcessId ? input.nameOf?.(p.daemonProcessId) : undefined) || p.name,
        ...(p.console ? { console: true as const } : p.command && p.command !== p.name ? { detail: p.command } : {}),
        status,
        facts,
        ...(interruption ? { interruption } : {}),
        ...(status === 'needs' && activity ? { blockedSince: activity.since } : {}),
        ...(status === 'working' && activity?.quiet ? { quiet: activity.quiet } : {}),
        ...(tileTurn ? { startedAt: tileTurn.startedAt } : {}),
        project: { repoPath: null },
        activate: { to: 'process', desktopId, processId: p.id },
        processId: p.id,
        tile: p.tile,
        activityId: p.activityId,
        ...(lastFailure ? { lastFailure } : {})
      });
    }
    for (const t of input.turns) {
      if (t.processId !== p.id || tiles.has(t.processId)) continue;
      if (t.workKey && liveWorkerKeys.has(t.workKey)) continue;
      push(terminalOf(t, p.hostKey));
    }
    for (const c of chatsByOwner.get(p.id) ?? []) push(chatOf(c, p.hostKey));
    for (const t of tasksByOwner.get(p.id) ?? []) push(taskOf(t));
  }
  // A turn whose process is not (or no longer) on this desktop is still live work here.
  for (const t of input.turns) {
    if (processIds.has(t.processId)) continue;
    if (t.workKey && liveWorkerKeys.has(t.workKey)) continue;
    push(terminalOf(t, processes[0]?.hostKey ?? 'local'));
  }
  for (const c of chatsByOwner.get(null) ?? []) push(chatOf(c, null));
  for (const t of tasksByOwner.get(null) ?? []) push(taskOf(t));

  return { nodes: out, cache };
}

const PROVIDER_NAME: Record<AgentProvider, string> = { claude: 'Claude', acp: 'ACP', copilot: 'Copilot' };

/**
 * The desktop process a row stands for: a process row's own, and for a chat the agent process
 * that IS the chat. A chat's owner is the shell that opened it, which has its own row, so the
 * owner is never the answer: reading it gave every chat row no process at all (no process-row,
 * no foreground mark, no close or menu) once chats became desktop processes.
 */
export function nodeProcessId(node: RailNode): string | undefined {
  if (node.kind === 'process') return node.processId;
  if (node.kind === 'agent') return node.processId;
  return undefined;
}

/** Field-by-field equality, one level into nested plain objects (`facts`, `activate`, ...). */
export function sameNode(a: RailNode, b: RailNode): boolean {
  if (a === b) return true;
  const ak = Object.keys(a) as (keyof RailNode)[];
  if (ak.length !== Object.keys(b).length) return false;
  for (const k of ak) {
    const x = a[k] as unknown;
    const y = (b as unknown as Record<string, unknown>)[k];
    if (x === y) continue;
    if (!x || !y || typeof x !== 'object' || typeof y !== 'object') return false;
    const xk = Object.keys(x);
    if (xk.length !== Object.keys(y).length) return false;
    for (const f of xk) {
      if ((x as Record<string, unknown>)[f] !== (y as Record<string, unknown>)[f]) return false;
    }
  }
  return true;
}

// --- What a row shows --------------------------------------------------------------------------

export const CHILD_LIMIT = 10;

/**
 * §4.1: more than ten children shows the first ten in position order, plus any blocked or failed
 * child beyond them (appended in position order), then "+ n more". Never re-sorted by state.
 * `kept` are later ones that were shown and must stay though their state no longer asks for it (`railStore.keepLate`);
 * `late` is every such row now: past the limit, and not there for being a process.
 * A desktop process is never folded away either: the rail is where processes are switched (there
 * is no taskbar), so one hidden behind "+ n more" could not be reached in one click.
 */
export function visibleChildren(nodes: readonly RailNode[], kept?: ReadonlySet<string>): { shown: RailNode[]; hidden: number; late: string[] } {
  const shown = nodes.slice(0, CHILD_LIMIT);
  const late: string[] = [];
  for (const n of nodes.slice(CHILD_LIMIT)) {
    if (n.kind !== 'process') {
      if (!(isBlockedNode(n) || n.status === 'needs' || n.status === 'failed' || n.status === 'lost' || kept?.has(n.key))) continue;
      late.push(n.key);
    }
    shown.push(n);
  }
  return { shown, hidden: nodes.length - shown.length, late };
}

/**
 * A terminal program that is running but that the daemon cannot call busy. Its classifier asserts
 * `working` only for agent CLIs it has a rule for; a dev server, `htop` or a build in a PTY is
 * `unknown` however long it runs, so its node is `quiet`. It is running all the same, until it
 * exits: said as `running`, never as `working` or `idle`. A terminal the daemon calls `idle` is not,
 * and neither is an agent whose state it does not know (`noStatusWord`).
 */
export function isRunningPty(n: RailNode): boolean {
  if (n.status !== 'quiet' || n.facts.activity === 'idle' || n.facts.agent) return false;
  return (n.kind === 'terminal' && n.pty) || (n.kind === 'process' && n.tile);
}

/** A desktop's children, counted for its badge and its accessible name. */
export interface NodeAggregate {
  total: number;
  needs: number;
  working: number;
  /** Working but gone quiet (the daemon's `quiet` fact on the node): counted here, not under `working`. */
  quiet: number;
  /** Terminal programs the daemon has no word for (`isRunningPty`): neither working nor at rest. */
  running: number;
  failed: number;
  /** Lost with a daemon that went away (`lost`): its own word, never "failed" — nothing it ran failed. */
  lost: number;
  disconnected: number;
  unverified: number;
}

export const EMPTY_AGGREGATE: NodeAggregate = Object.freeze({
  total: 0, needs: 0, working: 0, quiet: 0, running: 0, failed: 0, lost: 0, disconnected: 0, unverified: 0
});

export function aggregateNodes(nodes: readonly RailNode[]): NodeAggregate {
  if (nodes.length === 0) return EMPTY_AGGREGATE;
  const a = { total: nodes.length, needs: 0, working: 0, quiet: 0, running: 0, failed: 0, lost: 0, disconnected: 0, unverified: 0 };
  for (const n of nodes) {
    if (n.status === 'needs') a.needs++;
    else if (n.status === 'working' && n.quiet) a.quiet++;
    else if (n.status === 'working') a.working++;
    else if (n.status === 'failed') a.failed++;
    else if (n.status === 'lost') a.lost++;
    else if (n.status === 'disconnected') a.disconnected++;
    else if (n.status === 'unverified') a.unverified++;
    else if (isRunningPty(n)) a.running++;
  }
  return a;
}

export function sameAggregate(a: NodeAggregate, b: NodeAggregate): boolean {
  return a.total === b.total && a.needs === b.needs && a.working === b.working && a.quiet === b.quiet && a.running === b.running
    && a.failed === b.failed && a.lost === b.lost && a.disconnected === b.disconnected && a.unverified === b.unverified;
}

/**
 * A leaf's orb (§7.5), one map for every surface that draws a leaf's state: the rail row, the
 * Inbox, the filter results. Failed and lost share the filled square with ×, as the desktop tile
 * already drew them (`failed / lost` rank together, §2.4); lost was a ring + slash on the row and
 * in the Inbox, so a lost leaf disagreed with its own tile. A quiet leaf has none.
 */
export const LEAF_ORB: Record<LeafStatus, OrbState | null> = {
  needs: 'needs',
  working: 'working',
  quiet: null,
  done: 'done',
  failed: 'fail',
  exited: 'exit',
  lost: 'fail',
  disconnected: 'off',
  unverified: 'unv'
};

/** The tone a leaf's state word takes, wherever it is written (rail row, Inbox meta line). */
export const LEAF_TONE: Partial<Record<LeafStatus, 'needs' | 'err' | 'warn' | 'ok'>> = {
  needs: 'needs',
  failed: 'err',
  lost: 'err',
  disconnected: 'warn',
  unverified: 'warn',
  done: 'ok'
};

export type { Quiet };

/**
 * Stalled is not a status (§2.4): a working leaf the daemon says has gone quiet is drawn stalled. The status itself,
 * and so the Working section and every count, stay as they are.
 */
export function isStalled(status: LeafStatus, quiet: Quiet | null | undefined): boolean {
  return status === 'working' && !!quiet;
}

/** The state word a stalled leaf says instead of "working": how long, from the daemon's last sign of life. */
export function stalledWord(quiet: Quiet, now: number): string {
  const age = shortAge(quiet.since, now);
  return age === 'now' ? 'no output for a while' : `no output for ${age}`;
}

/**
 * The state word of an agent whose turn is over while work it started still runs (the daemon's
 * `phase: 'background'`): still working, never stalled — silence is expected — and never finished.
 */
export const IN_BACKGROUND_WORD = 'working';

/** A leaf's orb with stalled applied: the one function the row and the Inbox both draw. */
export function liveLeafOrb(status: LeafStatus, quiet: Quiet | null | undefined): OrbState | null {
  return isStalled(status, quiet) ? 'stalled' : LEAF_ORB[status];
}

/** Why a lost leaf is lost, said after the state word on every surface ("lost · daemon restarted", §4.1). */
export function lostReason(n: Pick<RailNode, 'status' | 'interruption' | 'facts'>): string | null {
  if (n.status !== 'lost') return null;
  return (n.interruption ?? n.facts.interruption) === 'daemon-restarted' ? 'daemon restarted' : null;
}

/** The state word a not-quiet child leads its meta line with (§7.4). */
export const STATUS_WORD: Record<LeafStatus, string> = {
  disconnected: 'disconnected',
  needs: 'needs you',
  working: 'working',
  quiet: '',
  done: 'done',
  failed: 'failed',
  // "ended", as the tile's own badge says (ExecutionBlock): a row has no exit code to show, and an
  // adopted terminal's end has none to know (exitCodeKnown: false) — "exited" read as a verdict.
  exited: 'ended',
  lost: 'lost',
  unverified: "can't verify"
};

// --- Close summary (B6a) -----------------------------------------------------------------------

/**
 * What was running on a desktop as it closes, counted by node kind: `blocked` is what waits on
 * the user, `live` is what keeps working. A quiet shell is neither — closing it loses nothing
 * the user is waiting for.
 */
export function closeSummaryOf(nodes: readonly RailNode[]): DesktopCloseSummary {
  const live: Record<string, number> = {};
  const blocked: Record<string, number> = {};
  for (const n of nodes) {
    if (n.status === 'needs') blocked[n.kind] = (blocked[n.kind] ?? 0) + 1;
    else if (n.status === 'working') live[n.kind] = (live[n.kind] ?? 0) + 1;
  }
  return { live, blocked };
}

const NOUN: Record<string, [string, string]> = {
  agent: ['agent', 'agents'],
  terminal: ['terminal', 'terminals'],
  process: ['process', 'processes'],
  task: ['task', 'tasks'],
  panel: ['panel', 'panels']
};

function total(counts: Record<string, number> | undefined): number {
  let n = 0;
  for (const v of Object.values(counts ?? {})) n += v;
  return n;
}

/** "2 agents and 1 terminal"; kinds in a fixed order, unknown kinds by their own name. */
export function countPhrase(counts: Record<string, number>): string {
  const order = ['agent', 'terminal', 'process', 'task'];
  const kinds = Object.keys(counts).filter((k) => counts[k] > 0)
    .sort((a, b) => (order.indexOf(a) + 1 || 99) - (order.indexOf(b) + 1 || 99) || a.localeCompare(b));
  const parts = kinds.map((k) => {
    const n = counts[k];
    const [one, many] = NOUN[k] ?? [k, k + 's'];
    return `${n} ${n === 1 ? one : many}`;
  });
  if (parts.length <= 1) return parts[0] ?? '';
  return `${parts.slice(0, -1).join(', ')} and ${parts.at(-1)}`;
}

/**
 * The close toast (§4.3). Always names the desktop. With nothing live: `Closed "scratch"`. With
 * work: `Closed "web". 2 agents keep working; 1 is waiting on you.`
 */
export function closeToastText(name: string, summary: DesktopCloseSummary | null | undefined): string {
  const head = `Closed "${name}"`;
  const liveN = total(summary?.live);
  const blockedN = total(summary?.blocked);
  if (!summary || (liveN === 0 && blockedN === 0)) return head;
  const sentences: string[] = [];
  if (liveN > 0) sentences.push(`${countPhrase(summary.live)} ${liveN === 1 ? 'keeps' : 'keep'} working`);
  if (blockedN > 0) {
    const who = liveN > 0 ? `${blockedN}` : countPhrase(summary.blocked);
    sentences.push(`${who} ${blockedN === 1 ? 'is' : 'are'} waiting on you`);
  }
  return `${head}. ${sentences.join('; ')}.`;
}

/** The Closed-here row's past-tense phrases: "1 agent was working", "1 was waiting on you". */
export function closedSummaryPhrases(summary: DesktopCloseSummary | null | undefined): string[] {
  if (!summary) return [];
  const liveN = total(summary.live);
  const blockedN = total(summary.blocked);
  const out: string[] = [];
  if (liveN > 0) out.push(`${countPhrase(summary.live)} ${liveN === 1 ? 'was' : 'were'} working`);
  if (blockedN > 0) {
    const who = liveN > 0 ? `${blockedN}` : countPhrase(summary.blocked);
    out.push(`${who} ${blockedN === 1 ? 'was' : 'were'} waiting on you`);
  }
  return out;
}

// --- Row text ------------------------------------------------------------------------------------

/** A row's age at the coarsest useful precision: "now", "4m", "2h", "3d" (§7.4: ages are never cut). */
export function shortAge(sinceMs: number, nowMs: number): string {
  const minutes = Math.floor(Math.max(0, nowMs - sinceMs) / 60000);
  if (minutes < 1) return 'now';
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours}h`;
  return `${Math.floor(hours / 24)}d`;
}

/** The time a row's age is measured from: how long it has waited on you, else how long it has run. */
export function nodeSince(n: RailNode): number | undefined {
  return n.status === 'needs' ? (n.blockedSince ?? n.startedAt) : n.startedAt;
}

const KIND_WORD: Record<RailNodeKind, string> = {
  process: 'shell',
  terminal: 'terminal',
  agent: 'agent',
  task: 'task',
  panel: 'panel'
};

/** "last command failed", then "exit 1" when the process said (a tile never carries this). */
export function lastFailurePhrases(n: RailNode): string[] {
  if (n.kind !== 'process' || !n.lastFailure) return [];
  return n.lastFailure.exit !== undefined ? ['last command failed to run', `exit ${n.lastFailure.exit}`] : ['last command failed to run'];
}

/**
 * A child row's accessible name (§5.3): what it is, its state, where, how long, and what Enter
 * does. "npm test, terminal, needs you, on devbox, 4m. Enter to open."
 */
export function nodeAccessibleName(n: RailNode, age: string | null): string {
  const kind = n.kind === 'process' && n.tile ? 'terminal' : n.kind === 'agent' && n.detail ? `${n.detail} agent` : KIND_WORD[n.kind];
  const parts = [
    n.title,
    kind,
    STATUS_WORD[n.status] || null,
    ...lastFailurePhrases(n),
    n.hostLabel ? `on ${n.hostLabel}` : null,
    age && age !== 'now' ? age : null
  ].filter(Boolean);
  return `${parts.join(', ')}. Enter to open.`;
}

/**
 * A program row's accessible name: the words it shows, in the order it shows them, so someone who says what they see
 * reaches it; then what only a badge or a colour says — a failure, the agent, else the kind of row.
 */
export function programAccessibleName(n: RailNode, shown: ReadonlyArray<string | null | undefined>, who?: string | null): string {
  const words = shown.filter((w): w is string => !!w);
  return [...words, ...lastFailurePhrases(n).filter((w) => !words.includes(w)), who ?? KIND_WORD[n.kind]].filter(Boolean).join(', ');
}

/** A desktop's children, counted for its accessible name: "1 needs you", "2 working". */
/**
 * What a desktop's terminals are doing, worst first, zeros omitted (core-state UI, Decision 7): disconnected, needs
 * you, failed, lost, quiet, working, running. A desktop whose terminals are all at rest says `idle` — never nothing, which read the same as
 * a desktop the window knows nothing about. Ended-successfully terminals are not counted.
 */
export function aggregatePhrases(a: NodeAggregate): string[] {
  const out: string[] = [];
  if (a.disconnected > 0) out.push(`${a.disconnected} disconnected`);
  if (a.needs > 0) out.push(`${a.needs} ${a.needs === 1 ? 'needs' : 'need'} you`);
  if (a.failed > 0) out.push(`${a.failed} failed`);
  // A terminal whose daemon went away: said as the loss it is ("lost · daemon restarted" on its own row), never as a
  // failure — the tablet's rail read "1 failed" for an inline claude a SIGTERM had taken, which named nothing.
  if (a.lost > 0) out.push(`${a.lost} lost`);
  if (a.quiet > 0) out.push(`${a.quiet} quiet`);
  if (a.working > 0) out.push(`${a.working} working`);
  if (a.running > 0) out.push(`${a.running} running`);
  if (a.unverified > 0) out.push(`${a.unverified} can't be verified`);
  if (out.length === 0) out.push('idle');
  return out;
}
