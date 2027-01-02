/**
 * The rail's structural cells (spec §2.5): small plain objects, one per key, holding only what a
 * node needs. Pure — no runes, no store imports — so the projections and the comparison a splitter
 * makes are unit-tested in the ordinary gate (IMPL-NOTES 1: effects do not run under vitest).
 *
 * A splitter reads one coarse store, projects every key with a function here, and hands the result
 * to {@link applyCells}, which compares against the LAST PROJECTION it wrote — a plain `Map` the
 * splitter owns, never the reactive cell map — and writes only the keys that differ, field by
 * field. Keys that are gone are deleted there and nowhere else: the splitter is the one owner that
 * deletes cells.
 */
import { CONSOLE_NAME } from '$lib/utils/console-face';
import { processDisplayName } from '$lib/utils/process-name';
import type { HostSetup } from '$lib/stores/connection.svelte';
import type { ProcessState, ProcessType } from '$lib/types/desktop';
import { desktopHomeKey } from '$lib/utils/desktop-home';

// --- Cell shapes -------------------------------------------------------------------------------

export interface ProcessCell {
  id: string;
  type: ProcessType;
  name: string;
  command: string;
  state: ProcessState;
  /** A desktop-level PTY: the tile is the terminal. */
  tile: boolean;
  /** The desktop's console (`cliRole` `cli`). */
  console?: true;
  /** The connection key its sessions live on (`'local'` for this PC). */
  hostKey: string;
  /** The backend's label for that host; null for local or a host not yet connected. */
  hostLabel: string | null;
  connectionStatus: string | null;
  /** A layout's terminal that waits for the user's Start: nothing runs in it yet. */
  waiting?: true;
  /** The id `processActivity` keys this process by: the daemon's process id for a tile. */
  activityId: string;
  daemonProcessId: string | null;
}

export interface StructureCell {
  name: string;
  /**
   * The desktop's home machine as a connection key (`utils/desktop-home.ts`): the daemon's stored fact, else the
   * first terminal's host. Null for a desktop that has never held a terminal.
   */
  homeHostKey?: string | null;
  foregroundProcessId: string | null;
  splitProcessId: string | null;
  processes: ProcessCell[];
}

export interface TaskCellEntry {
  id: string;
  title: string;
  branch: string;
  ownerProcessId: string;
  hostKey: string;
  /** The worker's durable work key, if one ever bound. */
  workerKey: string | null;
  /** A worker bound in this page (its block id is known); distinguishes ended from unknown. */
  workerSeen: boolean;
  /** Dirty plus untracked paths, as the task's status last reported them. */
  changed: number;
}

export interface TasksCell {
  tasks: TaskCellEntry[];
}

export interface PanelCellEntry {
  id: string;
  kind: string;
  repoPath: string;
  ownerProcessId: string | null;
}

export interface PanelsCell {
  panels: PanelCellEntry[];
}

export type InterruptionCellReason = 'daemon-restarted' | 'daemon-stopped' | 'held-elsewhere' | 'unverified';

export interface InterruptionCellEntry {
  id: string;
  reason: InterruptionCellReason;
  ownerProcessId: string | null;
  /** Only the sessions still lost to this interruption. */
  sessionIds: string[];
}

export interface InterruptionsCell {
  items: InterruptionCellEntry[];
}

/** The key of the interruptions cell for records no open desktop owns (the Inbox's, 2a). */
export const UNOWNED = 'unowned';

export interface HostCell {
  state: 'connected' | 'connecting' | 'reconnecting' | 'disconnected' | 'failed';
  attempt: number | null;
  maxAttempts: number | null;
  olderServer: boolean;
  /** What a host note says about a failed or connecting host (1d). */
  failureReason: string | null;
  error: string | null;
  stageMessage: string | null;
  /** What the host lacks (failureReason `hostsetupneeded`), and the command that fixes it. */
  setup?: HostSetup | null;
  /** Reconnecting, but long absent, and when it was last seen (epoch ms). */
  away?: boolean;
  lastSeen?: number | null;
}

// --- Projections -------------------------------------------------------------------------------

/** What the structure projection needs from a desktop; `Desktop` satisfies it. */
export interface DesktopLike {
  id: string;
  name: string;
  foregroundProcessId?: string | null;
  splitProcessId?: string | null;
  homeHostKey?: string | null;
  processes: ReadonlyArray<{
    id: string;
    type: ProcessType;
    name: string;
    command: string;
    state: ProcessState;
    connectionStatus?: string;
    daemonProcessId?: string;
    waiting?: string[];
    cliRole?: 'cli';
  }>;
}

export interface ResolvedHost {
  key: string;
  label: string | null;
}

export function projectStructure(
  desktop: DesktopLike,
  hostOf: (process: DesktopLike['processes'][number]) => ResolvedHost
): StructureCell {
  return {
    name: desktop.name,
    homeHostKey: desktopHomeKey(desktop, (p) => hostOf(p).key),
    foregroundProcessId: desktop.foregroundProcessId ?? null,
    splitProcessId: desktop.splitProcessId ?? null,
    // An agent process is the view of a chat the rail already lists as a chat (railSources'
    // chat registration); listing it again as a process would show every chat twice.
    processes: desktop.processes.filter((p) => p.type !== 'agent').map((p) => {
      const host = hostOf(p);
      return {
        id: p.id,
        type: p.type,
        // The one process-name rule: a shell named only after its host follows the host's name.
        name: p.cliRole === 'cli' ? CONSOLE_NAME : processDisplayName(p, host),
        ...(p.cliRole === 'cli' ? { console: true as const } : {}),
        command: p.command,
        state: p.state,
        tile: p.type === 'pty',
        hostKey: host.key,
        hostLabel: host.label,
        connectionStatus: p.connectionStatus ?? null,
        ...(p.waiting ? { waiting: true as const } : {}),
        activityId: p.daemonProcessId ?? p.id,
        daemonProcessId: p.daemonProcessId ?? null
      };
    })
  };
}

export function projectAllStructure(
  desktops: readonly DesktopLike[],
  hostOf: (process: DesktopLike['processes'][number]) => ResolvedHost
): Map<string, StructureCell> {
  const out = new Map<string, StructureCell>();
  for (const d of desktops) out.set(d.id, projectStructure(d, hostOf));
  return out;
}

/** What the task projection needs from a task; `Task` satisfies it. */
export interface TaskLike {
  id: string;
  title: string;
  branch: string;
  ownerProcessId: string;
  hostKey: string;
  workerId: string | null;
  workerKey: string | null;
  status: { dirty: number; untracked: number };
}

export function projectTasks(byDesktop: Readonly<Record<string, readonly TaskLike[]>>): Map<string, TasksCell> {
  const out = new Map<string, TasksCell>();
  for (const [desktopId, tasks] of Object.entries(byDesktop)) {
    if (!tasks || tasks.length === 0) continue;
    out.set(desktopId, {
      // Fields are COPIED: the task store mutates a task in place before replacing the record,
      // so a cell must never hold a shared object.
      tasks: tasks.map((t) => ({
        id: t.id,
        title: t.title,
        branch: t.branch,
        ownerProcessId: t.ownerProcessId,
        hostKey: t.hostKey,
        workerKey: t.workerKey,
        workerSeen: t.workerId !== null,
        changed: (t.status?.dirty ?? 0) + (t.status?.untracked ?? 0)
      }))
    });
  }
  return out;
}

export interface PanelLike {
  id: string;
  kind: string;
  target: { repoPath: string };
  ownerProcessId: string | null;
}

export function projectPanels(byDesktop: ReadonlyMap<string, readonly PanelLike[]>): Map<string, PanelsCell> {
  const out = new Map<string, PanelsCell>();
  for (const [desktopId, panels] of byDesktop) {
    if (panels.length === 0) continue;
    out.set(desktopId, {
      panels: panels.map((p) => ({
        id: p.id,
        kind: p.kind,
        repoPath: p.target.repoPath,
        ownerProcessId: p.ownerProcessId
      }))
    });
  }
  return out;
}

export interface InterruptionLike {
  id: string;
  reason: InterruptionCellReason;
  ownerProcessId?: string | null;
  sessionIds: readonly string[];
}

/**
 * Interruptions carry no desktop id: each is filed under the desktop that holds its owner process,
 * and under {@link UNOWNED} when none does. A record none of whose sessions is still lost is
 * dropped (dismissed or retried); a daemon-wide notice (`daemon-stopped`, no sessions) is kept.
 */
export function projectInterruptions(
  list: readonly InterruptionLike[],
  stillLost: (sessionId: string, reason: InterruptionCellReason) => boolean,
  desktopOfProcess: (processId: string) => string | undefined
): Map<string, InterruptionsCell> {
  const out = new Map<string, InterruptionsCell>();
  for (const i of list) {
    const sessionIds = i.sessionIds.filter((s) => stillLost(s, i.reason));
    if (i.sessionIds.length > 0 && sessionIds.length === 0) continue;
    const owner = i.ownerProcessId ?? null;
    const key = (owner && desktopOfProcess(owner)) || UNOWNED;
    const cell = out.get(key) ?? { items: [] };
    cell.items.push({ id: i.id, reason: i.reason, ownerProcessId: owner, sessionIds });
    out.set(key, cell);
  }
  return out;
}

export interface ConnectionStateLike {
  state: HostCell['state'];
  attempt?: number;
  maxAttempts?: number | null;
  failureReason?: string;
  error?: string;
  stageMessage?: string;
  setup?: HostSetup | null;
  away?: boolean;
  lastSeen?: number | null;
}

export function projectHosts(
  states: ReadonlyMap<string, ConnectionStateLike>,
  olderServer: (key: string) => boolean
): Map<string, HostCell> {
  const out = new Map<string, HostCell>();
  for (const [key, s] of states) {
    out.set(key, {
      state: s.state,
      attempt: s.attempt ?? null,
      maxAttempts: s.maxAttempts ?? null,
      olderServer: olderServer(key),
      failureReason: s.failureReason ?? null,
      error: s.error ?? null,
      stageMessage: s.stageMessage ?? null,
      ...(s.setup ? { setup: { ...s.setup } } : {}),
      ...(s.away ? { away: true, lastSeen: s.lastSeen ?? null } : {})
    });
  }
  return out;
}

// --- Comparison and writing --------------------------------------------------------------------

/**
 * Structural equality over plain data: primitives, arrays and plain objects, field by field.
 * Cells hold nothing else, so this is the whole comparison a splitter needs.
 */
export function cellEqual(a: unknown, b: unknown): boolean {
  if (a === b) return true;
  if (a === null || b === null || typeof a !== 'object' || typeof b !== 'object') return false;
  if (Array.isArray(a)) {
    if (!Array.isArray(b) || a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (!cellEqual(a[i], b[i])) return false;
    return true;
  }
  if (Array.isArray(b)) return false;
  const ak = Object.keys(a as object);
  const bk = Object.keys(b as object);
  if (ak.length !== bk.length) return false;
  for (const k of ak) {
    if (!Object.prototype.hasOwnProperty.call(b, k)) return false;
    if (!cellEqual((a as Record<string, unknown>)[k], (b as Record<string, unknown>)[k])) return false;
  }
  return true;
}

/** The write half of a cell map: a `SvelteMap` in the app, a plain `Map` in a test. */
export interface CellTarget<V> {
  set(key: string, value: V): unknown;
  delete(key: string): unknown;
}

export interface ApplyResult {
  written: number;
  deleted: number;
}

/**
 * Brings `target` in line with `next`, using `last` (plain, non-reactive, owned by the splitter) as
 * the record of what `target` holds. A key is written only when its projection differs from the one
 * last written, as a NEW object (a `SvelteMap` is shallow: mutating a held cell notifies nobody);
 * a key absent from `next` is deleted. `last` is updated to match. `equal` defaults to the deep
 * structural comparison; a relay of already-immutable values (a store that replaces the object on
 * every change) passes {@link sameItems} instead, which never looks inside them.
 */
export function applyCells<V>(
  target: CellTarget<V>,
  last: Map<string, V>,
  next: ReadonlyMap<string, V>,
  equal: (a: V, b: V) => boolean = cellEqual
): ApplyResult {
  let written = 0;
  let deleted = 0;
  for (const [key, value] of next) {
    const held = last.get(key);
    if (held !== undefined && equal(held, value)) continue;
    last.set(key, value);
    target.set(key, value);
    written++;
  }
  for (const key of [...last.keys()]) {
    if (next.has(key)) continue;
    last.delete(key);
    target.delete(key);
    deleted++;
  }
  return { written, deleted };
}

/**
 * Equality for a relayed value that is either one immutable object or a list of them: the same
 * object, or lists of the same objects in the same order. Never reads a field — a chat slot's
 * session is a class with rune-backed accessors, which a structural walk would see as `{}`.
 */
export function sameItems<V>(a: V, b: V): boolean {
  if (a === b) return true;
  if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
  return true;
}
