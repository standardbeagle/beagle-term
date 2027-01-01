/**
 * The one owner of the rail's per-desktop node derivations (spec v11 §2.5).
 *
 * Created once, under ONE `$effect.root`, and alive for as long as the app shows a rail at all —
 * collapsed or not, whichever lens is mounted. Rows, lenses and the close path only READ
 * `nodesOf(desktopId)` / `aggregateOf(desktopId)`; no component creates a node derivation.
 *
 * Two layers, so that "exactly one desktop's derivation ran" is true:
 *
 * 1. **Cells.** Keyed boxes of small plain objects (`rail-cells.ts`). A store that replaces a whole
 *    collection on every write is read ONLY by its splitter, an `$effect.pre` that projects every key and
 *    writes the cells whose projection changed. The comparison is against the splitter's own last
 *    projection, a plain `Map` (IMPL-NOTES 1), so a splitter never subscribes to the cells it writes.
 *    Cells are seeded synchronously before any effect exists (IMPL-NOTES 2).
 *
 *    The per-key stores the derivations need (turns by desktop, chat slots by desktop, activity by
 *    process, last failure by process) are `SvelteMap`s in their own stores, and a `SvelteMap` read
 *    of a key it does not hold subscribes to the WHOLE map — so a command starting on one idle
 *    desktop would wake every other idle desktop. They are therefore relayed into keyed cells the
 *    same way, compared by identity ({@link sameItems}): their values are replaced on every change.
 * 2. **Entries.** A `SvelteMap<desktopId, Entry>`; each entry is a child `$effect.root` holding
 *    that desktop's `$derived` node list and its identity cache, reading cells only (plus the chat
 *    sessions' own per-session state).
 *
 * Membership is `sync(ids)`, an explicit call from `desktopStore` through `rail-sources` — never an
 * effect. `sync([])` disposes every entry.
 */
import { SvelteMap } from 'svelte/reactivity';
import { untrack } from 'svelte';
import {
  applyCells,
  projectAllStructure,
  projectHosts,
  projectInterruptions,
  projectPanels,
  projectTasks,
  sameItems,
  UNOWNED,
  type CellTarget,
  type ConnectionStateLike,
  type DesktopLike,
  type HostCell,
  type InterruptionCellReason,
  type InterruptionLike,
  type InterruptionsCell,
  type PanelLike,
  type PanelsCell,
  type ResolvedHost,
  type StructureCell,
  type TaskLike,
  type TasksCell
} from './rail-cells';
import {
  aggregateNodes,
  buildDesktopNodes,
  closeSummaryOf,
  EMPTY_AGGREGATE,
  sameAggregate,
  type AgentProvider,
  type ChatFacts,
  type NodeAggregate,
  type RailNode,
  type TurnFacts
} from '$lib/utils/rail-nodes';
import type { DaemonActivity } from './process-activity.svelte';
import type { Quiet } from '$lib/utils/activity-state';
import { railSources } from './rail-sources';

/** A chat slot as the graph reads it; `AgentChatSlot` satisfies it. */
export interface ChatSlotLike {
  id: string;
  kind: AgentProvider;
  ownerProcessId: string | null;
  /** The chat's own desktop process, when the chat is one. */
  processId?: string | null;
  session: {
    sessionId: string | null;
    isConnected: boolean;
    isProcessing: boolean;
    blockedOnUser: boolean;
    /** The same, less an ask the user cleared (`AiChatSession.asksUser`). */
    asksUser?: boolean;
    askKey?: string | null;
    /** The question on a card its agent waits on. */
    pendingInputRequest?: { question: string } | null;
    /** A prompt of the chat's own is up: a permission, a sign-in. */
    providerNeedsInput?: boolean;
    init?: Record<string, unknown> | null;
  };
}

export interface ActivityLike {
  state: DaemonActivity;
  since: number;
  /** Working but gone quiet, as the daemon decided it; absent otherwise. */
  quiet?: Quiet | null;
  /** The agent CLI the daemon found in the terminal; absent for any other program. */
  agent?: string;
}

export interface FailureLike {
  exit?: number;
  reason: string;
}

type Entries<V> = Iterable<readonly [string, V]>;

/**
 * Everything the graph reads. Each is read by exactly one splitter, never by a derivation. The
 * app's sources are `appRailSources()` (rail.svelte.ts); tests pass their own.
 */
export interface RailGraphSources {
  desktops(): readonly DesktopLike[];
  /** Resolves a process's host; reads the session-manager store, so it is part of the structure split. */
  hostOf(process: DesktopLike['processes'][number]): ResolvedHost;
  tasksByDesktop(): Readonly<Record<string, readonly TaskLike[]>>;
  panelsByDesktop(): ReadonlyMap<string, readonly PanelLike[]>;
  interruptions(): readonly InterruptionLike[];
  stillLost(sessionId: string, reason: InterruptionCellReason): boolean;
  connectionStates(): ReadonlyMap<string, ConnectionStateLike>;
  olderServer(key: string): boolean;
  /** Live turns by desktop. */
  turns(): Entries<readonly TurnFacts[]>;
  /** Open chat slots by desktop. */
  chatSlots(): Entries<readonly ChatSlotLike[]>;
  /** The daemon's activity by activity id (`daemonProcessId ?? id`). */
  activity(): Entries<ActivityLike>;
  /** The last failed command by process id, until the next starts. */
  failures(): Entries<FailureLike>;
  /** What the daemon calls a terminal (`TerminalNaming`), by daemon process id; absent from an older daemon. */
  nameOf?(activityId: string): string | undefined;
}

export type SplitterName =
  | 'structure' | 'tasks' | 'panels' | 'interruptions' | 'hosts'
  | 'turns' | 'chats' | 'activity' | 'failures';

const SPLITTERS: readonly SplitterName[] = [
  'structure', 'tasks', 'panels', 'interruptions', 'hosts', 'turns', 'chats', 'activity', 'failures'
];

/** Plain counters, never reactive: read by the budget tests. */
export interface RailGraphCounters {
  passes: Record<SplitterName, number>;
  writes: Record<SplitterName, number>;
  /** Node-list derivations run, per desktop. */
  derivations: Map<string, number>;
  entriesCreated: number;
  entriesDisposed: number;
}

interface Entry {
  nodes(): RailNode[];
  aggregate(): NodeAggregate;
  hosts(): readonly DesktopHost[];
  dispose(): void;
}

/** A remote host a desktop's processes run on: what a host note (1d) is about. */
export interface DesktopHost {
  key: string;
  /** The backend's label; null before the host has connected once. */
  label: string | null;
}

const NO_NODES: RailNode[] = [];
const NO_HOSTS: readonly DesktopHost[] = Object.freeze([]);
const LOCAL_HOST = 'local';
const NO_TURNS: readonly TurnFacts[] = Object.freeze([]);
const NO_SLOTS: readonly ChatSlotLike[] = Object.freeze([]);

class Box<V> {
  value = $state.raw<V | undefined>(undefined);
  constructor(value: V | undefined) {
    this.value = value;
  }
}

/**
 * One reactive box per key, so a reader of key K subscribes to K alone — including while K holds
 * nothing. Boxes are made by `set` and `ensure`, never by `get`: a signal created inside the
 * derivation that reads it is not tracked by it (Svelte treats it as that reaction's own). A read
 * of a key with no box yet falls back to the `added` signal, which every new box bumps, and the
 * graph `ensure`s the keys it knows will be read so that fallback stays rare.
 */
class KeyedCells<V> implements CellTarget<V> {
  #boxes = new Map<string, Box<V>>();
  #added = $state(0);

  get(key: string): V | undefined {
    const box = this.#boxes.get(key);
    if (box) return box.value;
    void this.#added;
    return undefined;
  }

  set(key: string, value: V): void {
    const box = this.#boxes.get(key);
    if (box) box.value = value;
    else this.#create(key, value);
  }

  delete(key: string): void {
    const box = this.#boxes.get(key);
    if (box) box.value = undefined;
  }

  /** Makes empty boxes for keys about to be read. */
  ensure(keys: Iterable<string>): void {
    for (const key of keys) if (!this.#boxes.has(key)) this.#create(key, undefined);
  }

  /** Drops the box of a key nobody will read again, if it is empty. */
  forget(key: string): void {
    if (this.#boxes.get(key)?.value === undefined) this.#boxes.delete(key);
  }

  #create(key: string, value: V | undefined) {
    this.#boxes.set(key, new Box(value));
    this.#added++;
  }
}

/** A chat's structural name: its prompt, else the agent command, else the provider. */
export function chatTitle(slot: ChatSlotLike): string {
  const init = slot.session.init ?? {};
  const prompt = typeof init.initialPrompt === 'string' ? init.initialPrompt.trim() : '';
  if (prompt) return prompt;
  const named = slot.kind === 'acp' ? init.command : undefined;
  if (typeof named === 'string' && named) return named;
  return slot.kind === 'claude' ? 'Claude' : slot.kind === 'acp' ? 'ACP agent' : 'Copilot (legacy)';
}

function chatFacts(slot: ChatSlotLike): ChatFacts {
  return {
    slotId: slot.id,
    provider: slot.kind,
    title: chatTitle(slot),
    ownerProcessId: slot.ownerProcessId,
    processId: slot.processId ?? null,
    sessionId: slot.session.sessionId,
    connected: slot.session.isConnected,
    processing: slot.session.isProcessing,
    blockedOnUser: slot.session.asksUser ?? slot.session.blockedOnUser,
    askKey: slot.session.askKey ?? null,
    waitsOnCard: !!slot.session.pendingInputRequest && !slot.session.providerNeedsInput
  };
}

function turnFacts(t: TurnFacts): TurnFacts {
  return {
    ...(t.workKey !== undefined ? { workKey: t.workKey } : {}),
    ...(t.executionId !== undefined ? { executionId: t.executionId } : {}),
    processId: t.processId,
    command: t.command,
    startedAt: t.startedAt,
    pty: t.pty,
    ...(t.backgrounded ? { backgrounded: true } : {})
  };
}

const daemonIdOf = (workKey: string | undefined) => (workKey?.startsWith('pty:') ? workKey.slice(4) : null);

export function createRailGraph(src: RailGraphSources) {
  const structure = new KeyedCells<StructureCell>();
  const tasks = new KeyedCells<TasksCell>();
  const panels = new KeyedCells<PanelsCell>();
  const interruptions = new KeyedCells<InterruptionsCell>();
  const hosts = new KeyedCells<HostCell>();
  const turns = new KeyedCells<readonly TurnFacts[]>();
  const chats = new KeyedCells<readonly ChatSlotLike[]>();
  const activity = new KeyedCells<ActivityLike>();
  const failures = new KeyedCells<FailureLike>();
  const entries = new SvelteMap<string, Entry>();

  const last = {
    structure: new Map<string, StructureCell>(),
    tasks: new Map<string, TasksCell>(),
    panels: new Map<string, PanelsCell>(),
    interruptions: new Map<string, InterruptionsCell>(),
    hosts: new Map<string, HostCell>(),
    turns: new Map<string, readonly TurnFacts[]>(),
    chats: new Map<string, readonly ChatSlotLike[]>(),
    activity: new Map<string, ActivityLike>(),
    failures: new Map<string, FailureLike>()
  };
  /** process id → desktop id, written by the structure splitter; plain, so nothing subscribes. */
  let ownerIndex = new Map<string, string>();

  const zero = () => Object.fromEntries(SPLITTERS.map((n) => [n, 0])) as Record<SplitterName, number>;
  const counters: RailGraphCounters = {
    passes: zero(),
    writes: zero(),
    derivations: new Map(),
    entriesCreated: 0,
    entriesDisposed: 0
  };

  function count(name: SplitterName, r: { written: number; deleted: number }) {
    counters.passes[name]++;
    counters.writes[name] += r.written + r.deleted;
  }

  // --- Splitters (each reads one source; everything after the read is untracked) ---------------

  function splitStructure() {
    const ds = src.desktops();
    const next = projectAllStructure(ds, src.hostOf);
    untrack(() => {
      const index = new Map<string, string>();
      for (const d of ds) for (const p of d.processes) index.set(p.id, d.id);
      const ownersChanged = index.size !== ownerIndex.size || [...index].some(([p, d]) => ownerIndex.get(p) !== d);
      ownerIndex = index;
      // The per-process and per-host keys the derivations are about to read.
      for (const cell of next.values()) {
        hosts.ensure(cell.processes.map((p) => p.hostKey));
        activity.ensure(cell.processes.map((p) => p.activityId));
        failures.ensure(cell.processes.map((p) => p.id));
      }
      count('structure', applyCells(structure, last.structure, next));
      // Interruptions are filed by owner desktop: a process that moved desktops re-files them.
      if (ownersChanged) splitInterruptions();
    });
  }

  function splitInterruptions() {
    const next = projectInterruptions(src.interruptions(), src.stillLost, (p) => ownerIndex.get(p));
    untrack(() => count('interruptions', applyCells(interruptions, last.interruptions, next)));
  }

  function splitTasks() {
    const next = projectTasks(src.tasksByDesktop());
    untrack(() => {
      for (const cell of next.values()) hosts.ensure(cell.tasks.map((t) => t.hostKey));
      count('tasks', applyCells(tasks, last.tasks, next));
    });
  }

  function splitPanels() {
    const next = projectPanels(src.panelsByDesktop());
    untrack(() => count('panels', applyCells(panels, last.panels, next)));
  }

  function splitHosts() {
    const next = projectHosts(src.connectionStates(), src.olderServer);
    untrack(() => count('hosts', applyCells(hosts, last.hosts, next)));
  }

  function splitTurns() {
    const next = new Map<string, readonly TurnFacts[]>();
    for (const [desktopId, list] of src.turns()) if (list.length > 0) next.set(desktopId, list.map(turnFacts));
    untrack(() => {
      for (const list of next.values()) {
        activity.ensure(list.map((t) => daemonIdOf(t.workKey)).filter((d): d is string => d !== null));
      }
      count('turns', applyCells(turns, last.turns, next));
    });
  }

  function splitChats() {
    const next = new Map<string, readonly ChatSlotLike[]>();
    for (const [desktopId, slots] of src.chatSlots()) if (slots.length > 0) next.set(desktopId, [...slots]);
    untrack(() => count('chats', applyCells(chats, last.chats, next, sameItems)));
  }

  function splitActivity() {
    const next = new Map(src.activity());
    untrack(() => count('activity', applyCells(activity, last.activity, next, sameItems)));
  }

  function splitFailures() {
    const next = new Map(src.failures());
    untrack(() => count('failures', applyCells(failures, last.failures, next, sameItems)));
  }

  // --- Entries -----------------------------------------------------------------------------------

  function makeEntry(desktopId: string): Entry {
    let cache = new Map<string, RailNode>();
    let lastList: RailNode[] = NO_NODES;
    let lastAgg: NodeAggregate = EMPTY_AGGREGATE;
    let readNodes: () => RailNode[] = () => NO_NODES;
    let readAgg: () => NodeAggregate = () => EMPTY_AGGREGATE;
    let lastHosts: readonly DesktopHost[] = NO_HOSTS;
    let readHosts: () => readonly DesktopHost[] = () => NO_HOSTS;

    const dispose = $effect.root(() => {
      const list = $derived.by(() => {
        counters.derivations.set(desktopId, (counters.derivations.get(desktopId) ?? 0) + 1);
        const built = buildDesktopNodes(
          {
            desktopId,
            structure: structure.get(desktopId),
            tasks: tasks.get(desktopId),
            interruptions: interruptions.get(desktopId),
            turns: turns.get(desktopId) ?? NO_TURNS,
            chats: (chats.get(desktopId) ?? NO_SLOTS).map(chatFacts),
            hostOf: (key) => hosts.get(key),
            activityOf: (id) => activity.get(id),
            lastFailureOf: (id) => failures.get(id),
            nameOf: (id) => src.nameOf?.(id)
          },
          cache
        );
        cache = built.cache;
        // The same nodes in the same order are the same list: readers of it stay asleep.
        const same = built.nodes.length === lastList.length && built.nodes.every((n, i) => n === lastList[i]);
        if (!same) lastList = built.nodes;
        return lastList;
      });
      const agg = $derived.by(() => {
        const a = aggregateNodes(list);
        if (!sameAggregate(a, lastAgg)) lastAgg = a;
        return lastAgg;
      });
      // The remote hosts this desktop's processes run on, first-seen order: one host note each
      // while that host is not connected. Read from the structure cell alone, and the same list
      // while the same hosts are there, so a note row does not re-render on unrelated changes.
      const hostList = $derived.by(() => {
        const cell = structure.get(desktopId);
        const next: DesktopHost[] = [];
        for (const p of cell?.processes ?? []) {
          if (p.hostKey === LOCAL_HOST || next.some((h) => h.key === p.hostKey)) continue;
          next.push({ key: p.hostKey, label: p.hostLabel });
        }
        const same = next.length === lastHosts.length
          && next.every((h, i) => h.key === lastHosts[i].key && h.label === lastHosts[i].label);
        if (!same) lastHosts = next.length === 0 ? NO_HOSTS : next;
        return lastHosts;
      });
      readNodes = () => list;
      readAgg = () => agg;
      readHosts = () => hostList;
    });

    return {
      nodes: () => readNodes(),
      aggregate: () => readAgg(),
      hosts: () => readHosts(),
      dispose
    };
  }

  const desktopKeyed = [structure, tasks, panels, interruptions, turns, chats] as const;

  /** Brings the entries in line with the desktops that exist. The one place entries come and go. */
  function sync(desktopIds: readonly string[]) {
    untrack(() => {
      const wanted = new Set(desktopIds);
      for (const [id, entry] of [...entries]) {
        if (wanted.has(id)) continue;
        entry.dispose();
        entries.delete(id);
        counters.derivations.delete(id);
        counters.entriesDisposed++;
        for (const cells of desktopKeyed) cells.forget(id);
      }
      for (const cells of desktopKeyed) cells.ensure(desktopIds);
      for (const id of desktopIds) {
        if (entries.has(id)) continue;
        entries.set(id, makeEntry(id));
        counters.entriesCreated++;
      }
    });
  }

  // --- Construction: seed, then effects ----------------------------------------------------------

  // IMPL-NOTES 2: the cells exist before the first effect runs or anything reads an entry.
  untrack(() => {
    splitStructure();
    splitTasks();
    splitPanels();
    splitInterruptions();
    splitHosts();
    splitTurns();
    splitChats();
    splitActivity();
    splitFailures();
  });

  const disposeRoot = $effect.root(() => {
    // Before the page is drawn, never after: a cell written in a plain `$effect` lands when this pass has drawn its
    // lists already, and Svelte (5.62 to 5.64) then loses the second drawing. A desktop whose docked terminal came back
    // into the console stayed at "2 running".
    $effect.pre(splitStructure);
    $effect.pre(splitTasks);
    $effect.pre(splitPanels);
    $effect.pre(splitInterruptions);
    $effect.pre(splitHosts);
    $effect.pre(splitTurns);
    $effect.pre(splitChats);
    $effect.pre(splitActivity);
    $effect.pre(splitFailures);
    // The standing reader: keeps every desktop's list and aggregate live while nothing on screen
    // reads them (rail collapsed, another lens), so a badge is right the moment it is shown.
    $effect(() => {
      for (const entry of entries.values()) entry.aggregate();
    });
  });

  return {
    sync,
    /** A desktop's children in position order; empty for an unknown desktop. */
    nodesOf(desktopId: string): RailNode[] {
      return entries.get(desktopId)?.nodes() ?? NO_NODES;
    },
    aggregateOf(desktopId: string): NodeAggregate {
      return entries.get(desktopId)?.aggregate() ?? EMPTY_AGGREGATE;
    },
    /** The remote hosts a desktop runs on, first-seen order; empty for an unknown desktop. */
    hostsOf(desktopId: string): readonly DesktopHost[] {
      return entries.get(desktopId)?.hosts() ?? NO_HOSTS;
    },
    /** What was live and blocked on a desktop right now, for `desktop:close` (B6a). */
    closeSummary(desktopId: string) {
      const entry = untrack(() => entries.get(desktopId));
      return entry ? closeSummaryOf(untrack(() => entry.nodes())) : null;
    },
    hostCell(key: string): HostCell | undefined {
      return hosts.get(key);
    },
    /** Test seams. */
    get entryIds(): string[] {
      return [...entries.keys()];
    },
    unownedInterruptions(): InterruptionsCell | undefined {
      return interruptions.get(UNOWNED);
    },
    counters,
    dispose() {
      sync([]);
      disposeRoot();
    }
  };
}

export type RailGraph = ReturnType<typeof createRailGraph>;

/**
 * Wires a graph to `rail-sources`: membership from `setDesktops` and the resets, and the close
 * summary `desktopStore.closeDesktop` sends. Returns the disposer of both registrations.
 */
export function connectRailGraph(graph: RailGraph): () => void {
  const offSync = railSources.onSync((ids) => graph.sync(ids));
  const offSummary = railSources.provideCloseSummary((id) => graph.closeSummary(id));
  return () => {
    offSync();
    offSummary();
  };
}
