/**
 * The turn index: live units of work — a command that is running, a terminal that is running —
 * written at the transitions that create, rename, move and end them.
 *
 * Why an index and not a derivation over `executions`: output replaces the tab state on every
 * chunk, an execution's id changes after it is created (`pending-…` → the server's id), a pending
 * row can be swapped for a different block (`sm:exec:routed`), and a running terminal can move from
 * a block to a tile (docking). So a turn is keyed by its WORK KEY as soon as it has one —
 * `cmd:<processId>:<serverExecutionId>` for a command, `pty:<daemonProcessId>` for a terminal —
 * and the block showing it is only a pointer the turn carries.
 *
 * `endTime` on a block is presentation (it stops the spinner, and backgrounding sets it while the
 * command still runs). The lifecycle fact is the turn LEAVING this index (`finished`), which is
 * idempotent on the turn: two paths that report one end produce one transition.
 *
 * Retiring a block (clear, dismiss, a process retired) forgets the turn that still points at that
 * block, and is NOT an ending: `onEnded` fires only for `finished*`. The hooks are registered with
 * the desktop store's process runtime (`register`), the one mechanism that retires per-execution
 * bookkeeping.
 *
 * Holds live turns only. Written in phase 1c-i; nothing visible reads it yet.
 */
import { SvelteMap } from 'svelte/reactivity';
import type { SpawnedLaunch } from './launch';
import { outcomeAlerts, type RunOutcome } from '../utils/run-outcome';

export type EndReason = 'complete' | 'stopped' | 'cancelled-pending' | 'pty-exit' | 'failed-start' | 'lost';

export interface TurnEnd {
  exit?: number;
  reason: EndReason;
  /** How it ended, as the daemon classified it (run-outcome.ts). Only an outcome that alerts is a failure here. */
  outcome?: RunOutcome;
}

export interface Turn {
  /** `cmd:<processId>:<serverExecutionId>` or `pty:<daemonProcessId>`; unset while pending. */
  workKey?: string;
  /** The block showing it, if a block does. Cleared when a dock moves the work to a tile. */
  executionId?: string;
  processId: string;
  desktopId: string;
  command: string;
  startedAt: number;
  pty: boolean;
  backgrounded?: boolean;
  launch?: SpawnedLaunch;
}

/** What a turn that started without a pending row needs to exist. */
export interface TurnOrigin {
  processId: string;
  desktopId: string;
  command: string;
  startedAt?: number;
}

export interface TurnEnded {
  turn: Turn;
  end: TurnEnd;
  /** The user did not end it themselves, so it is something to come back to (3.7). */
  producesReturn: boolean;
}

export interface LastOutcome {
  exit?: number;
  reason: EndReason;
}

/** An ending the user caused (a stop, a cancelled pending row) files nothing to come back to. */
export function endProducesReturn(reason: EndReason): boolean {
  return reason === 'complete' || reason === 'pty-exit' || reason === 'failed-start' || reason === 'lost';
}

/**
 * Whether an ending is a failure to come back to. Lost and failed-to-start are the machinery's, known here. A
 * command or terminal that ran to its end failed only when the daemon says the machinery did (`outcome.alerts`):
 * one that exited non-zero with failing tests delivered its verdict, and that is not a failure of the terminal.
 */
function isFailure(end: TurnEnd): boolean {
  if (end.reason === 'lost' || end.reason === 'failed-start') return true;
  if (end.reason === 'complete' || end.reason === 'pty-exit') return outcomeAlerts(end.outcome);
  return false;
}

export function commandWorkKey(processId: string, serverExecutionId: string): string {
  return `cmd:${processId}:${serverExecutionId}`;
}

export function ptyWorkKey(daemonProcessId: string): string {
  return `pty:${daemonProcessId}`;
}

interface RetireSource {
  onRetireExecution(hook: (executionId: string) => void): () => void;
  onRetireProcess(hook: (processId: string) => void): () => void;
}

export function createTurnIndex() {
  /** Primary key → turn: the work key once set, the pending id before that. */
  const turns = new Map<string, Turn>();
  /** Block id → primary key, for the calls that name a block. */
  const keyByExecution = new Map<string, string>();
  /** Per desktop, the turns it holds — the reactive read (one desktop's change wakes that desktop). */
  const byDesktop = new SvelteMap<string, readonly Turn[]>();
  /** Per process, its last FAILED ending, until the next turn starts there. */
  const outcomes = new SvelteMap<string, LastOutcome>();
  const endedHooks = new Set<(e: TurnEnded) => void>();

  function publish(desktopId: string) {
    const list = [...turns.values()].filter((t) => t.desktopId === desktopId);
    if (list.length === 0) byDesktop.delete(desktopId);
    else byDesktop.set(desktopId, list);
  }

  function put(key: string, turn: Turn, previous?: { key: string; turn: Turn }) {
    if (previous) {
      turns.delete(previous.key);
      if (previous.turn.executionId && keyByExecution.get(previous.turn.executionId) === previous.key) {
        keyByExecution.delete(previous.turn.executionId);
      }
    }
    turns.set(key, turn);
    if (turn.executionId) keyByExecution.set(turn.executionId, key);
    publish(turn.desktopId);
    if (previous && previous.turn.desktopId !== turn.desktopId) publish(previous.turn.desktopId);
  }

  function remove(key: string): Turn | undefined {
    const turn = turns.get(key);
    if (!turn) return undefined;
    turns.delete(key);
    if (turn.executionId && keyByExecution.get(turn.executionId) === key) keyByExecution.delete(turn.executionId);
    publish(turn.desktopId);
    return turn;
  }

  function lookup(executionId: string): { key: string; turn: Turn } | undefined {
    const key = keyByExecution.get(executionId);
    const turn = key !== undefined ? turns.get(key) : undefined;
    return key !== undefined && turn ? { key, turn } : undefined;
  }

  function end(key: string, how: TurnEnd): Turn | undefined {
    const turn = remove(key);
    if (!turn) return undefined;
    if (isFailure(how)) outcomes.set(turn.processId, { exit: how.exit, reason: how.reason });
    const event: TurnEnded = { turn, end: how, producesReturn: endProducesReturn(how.reason) };
    for (const hook of [...endedHooks]) hook(event);
    return turn;
  }

  /** The page forgot a block: forget the turn that still points at it. Not an ending. */
  function retireExecution(executionId: string) {
    const found = lookup(executionId);
    if (found) remove(found.key);
  }

  /** The page forgot a process: forget its turns and its outcome. Not an ending. */
  function retireProcess(processId: string) {
    for (const [key, turn] of [...turns]) if (turn.processId === processId) remove(key);
    outcomes.delete(processId);
  }

  return {
    /** `execute` queued a command: its pending row is the turn until the server names it. */
    pending(turn: Turn & { executionId: string }) {
      if (keyByExecution.has(turn.executionId)) return;
      put(turn.executionId, { ...turn, workKey: undefined });
    },

    /**
     * The server confirmed a start: a RENAME of the pending turn to the server's id, which is
     * where it gets its work key. A start with no pending row (another window's command, a
     * reattach) creates the turn from `origin`.
     */
    started(pendingId: string | undefined, executionId: string, startedAt: number, origin?: TurnOrigin) {
      const found = pendingId !== undefined ? lookup(pendingId) : undefined;
      if (found) {
        const workKey = commandWorkKey(found.turn.processId, executionId);
        outcomes.delete(found.turn.processId);
        put(workKey, { ...found.turn, workKey, executionId, startedAt }, found);
        return;
      }
      if (!origin || lookup(executionId)) return;
      const workKey = commandWorkKey(origin.processId, executionId);
      if (turns.has(workKey)) return;
      outcomes.delete(origin.processId);
      put(workKey, {
        workKey, executionId, processId: origin.processId, desktopId: origin.desktopId,
        command: origin.command, startedAt, pty: false
      });
    },

    /** The server's id collided with a block that already exists: the pending row is dropped. */
    dropped(pendingId: string) {
      const found = lookup(pendingId);
      if (found) remove(found.key);
    },

    /** `sm:exec:routed`: the pending row was swapped for a PTY block. Same turn, new block. */
    replaced(pendingId: string, ptyExecutionId: string) {
      const found = lookup(pendingId);
      if (!found) return;
      put(found.key, { ...found.turn, executionId: ptyExecutionId, pty: true }, found);
    },

    /**
     * A terminal block learned its daemon process: the turn moves under `pty:<id>`. Create-or-
     * update — a terminal that was never a pending command (`/x htop`, `/tile`) gets its turn here.
     * A turn already under that key (an adopted tile's) is left as it is.
     */
    bound(executionId: string, daemonProcessId: string, launch: SpawnedLaunch | undefined, origin?: TurnOrigin) {
      const workKey = ptyWorkKey(daemonProcessId);
      if (turns.has(workKey)) return;
      const found = lookup(executionId);
      if (found) {
        put(workKey, { ...found.turn, workKey, pty: true, ...(launch ? { launch } : {}) }, found);
        return;
      }
      if (!origin) return;
      outcomes.delete(origin.processId);
      put(workKey, {
        workKey, executionId, processId: origin.processId, desktopId: origin.desktopId,
        command: origin.command, startedAt: origin.startedAt ?? Date.now(), pty: true,
        ...(launch ? { launch } : {})
      });
    },

    /** The block left the foreground; the work did not end. */
    backgrounded(executionId: string) {
      const found = lookup(executionId);
      if (!found || found.turn.backgrounded) return;
      put(found.key, { ...found.turn, backgrounded: true }, found);
    },

    /**
     * Docking: the running process moves from a block in a shell's transcript to a tile. Same
     * work key, same `startedAt`; the tile is its process now and no block points at it, so
     * retiring the old block afterwards leaves the turn alone.
     */
    adopt(workKey: string, to: { processId: string }) {
      const turn = turns.get(workKey);
      if (!turn) return;
      put(workKey, { ...turn, processId: to.processId, executionId: undefined }, { key: workKey, turn });
    },

    /** The work ended. Idempotent: a turn it does not hold is a no-op. Returns the turn it removed. */
    finished(executionId: string, how: TurnEnd): Turn | undefined {
      const found = lookup(executionId);
      return found ? end(found.key, how) : undefined;
    },

    /** `process:exited`: ends a terminal's turn whichever block or tile shows it. Idempotent. */
    finishedByWorkKey(workKey: string, how: TurnEnd): Turn | undefined {
      return end(workKey, how);
    },

    /** Restore: turns found still running. Emits nothing — a restore is not a transition. */
    hydrate(list: readonly Turn[]) {
      for (const turn of list) {
        const key = turn.workKey ?? turn.executionId;
        if (!key || turns.has(key) || (turn.executionId && keyByExecution.has(turn.executionId))) continue;
        put(key, { ...turn });
      }
    },

    /** The transition-consumer seam. No subscriber until the Inbox writes returns. */
    onEnded(cb: (e: TurnEnded) => void): () => void {
      endedHooks.add(cb);
      return () => { endedHooks.delete(cb); };
    },

    forDesktop: (desktopId: string): readonly Turn[] => byDesktop.get(desktopId) ?? [],
    byWorkKey: (key: string): Turn | undefined => turns.get(key),
    byExecutionId: (executionId: string): Turn | undefined => lookup(executionId)?.turn,
    /** The process's last failed ending, until the next turn starts on it. A success leaves nothing. */
    lastOutcome: (processId: string): LastOutcome | undefined => outcomes.get(processId),
    /** Every desktop's turns and every process's last failure, for the rail's relays (spec §2.5). */
    allByDesktop: (): Iterable<readonly [string, readonly Turn[]]> => byDesktop.entries(),
    allOutcomes: (): Iterable<readonly [string, LastOutcome]> => outcomes.entries(),
    all: (): Turn[] => [...turns.values()],

    retireExecution,
    retireProcess,

    /** Registers the retire hooks once with the store's process runtime. */
    register(source: RetireSource): () => void {
      const a = source.onRetireExecution(retireExecution);
      const b = source.onRetireProcess(retireProcess);
      return () => { a(); b(); };
    },

    reset() {
      turns.clear();
      keyByExecution.clear();
      byDesktop.clear();
      outcomes.clear();
    }
  };
}

export type TurnIndex = ReturnType<typeof createTurnIndex>;

export const turnIndex = createTurnIndex();
