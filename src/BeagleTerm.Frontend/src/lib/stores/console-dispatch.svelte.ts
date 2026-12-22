/**
 * Accepted commands that outlive the window that accepted them (docs/features/cli.md, Decision 6): after a reload, or
 * in a second window, a CLI's `waiting` rows are still the daemon's, and they run once their machine's shell is up.
 * Every dispatch takes a lease first (`waiting → dispatching`, compare-and-set), so two windows never run one row; a
 * lease that ended without word reads `unknown` and the user checks it. A row accepted more than ten minutes ago asks
 * before it runs. Moves the daemon recorded come back as stubs, and a moved terminal that exits marks its stub ended.
 */
import { tryRequest } from './rpc';
import { on } from './messages';
import { consoleStore } from './console.svelte';
import { consoleUi } from './console-ui.svelte';
import { consoleMoves, type MoveStub } from './console-moves.svelte';
import type { DesktopProcess } from '../types/desktop';
import type { ExecutionTarget } from './execution-actions.svelte';

/** A row older than this asks "Still run?" before it starts. */
export const STILL_RUN_AFTER_MS = 10 * 60_000;

interface QueueRow {
  requestId: string;
  seq: number;
  hostKey: string;
  command: string;
  state: string;
  createdAt: string;
}

interface MoveRow {
  daemonProcessId: string;
  consoleId: string;
  executionId?: string | null;
  hostKey?: string | null;
  seq?: number | null;
  name?: string | null;
  place: { desktopId?: string | null; kind: string };
  endedAt?: string | null;
}

/** `2h ago`, `14 min ago`. */
export function agoText(at: number, now: number): string {
  const mins = Math.max(1, Math.round((now - at) / 60_000));
  return mins < 60 ? `${mins} min ago` : mins < 48 * 60 ? `${Math.round(mins / 60)}h ago` : `${Math.round(mins / 1440)} days ago`;
}

/** What a restored row does: run when its machine is up, ask first when it is old, or wait for the user. */
export function restoredAction(row: Pick<QueueRow, 'state' | 'createdAt'>, now: number): 'run' | 'ask' | 'unknown' | 'none' {
  if (row.state === 'unknown') return 'unknown';
  if (row.state !== 'waiting') return 'none';
  return now - Date.parse(row.createdAt) > STILL_RUN_AFTER_MS ? 'ask' : 'run';
}

type Run = (target: ExecutionTarget, command: string, bash: boolean) => boolean;

function createConsoleDispatch() {
  const resumed = new Set<string>();
  let unsubExit: (() => void) | null = null;

  async function dispatchRow(cli: DesktopProcess, desktopId: string, row: QueueRow, run: Run, fallbackBash: boolean): Promise<void> {
    const machine = consoleStore.machinesOf(cli).find((m) => m.hostKey === row.hostKey);
    if (!machine) return;
    const go = async () => {
      const lease = await tryRequest<{ moved?: boolean }>('desktop:consoleClaim', {
        consoleId: cli.id, acceptId: row.requestId, from: 'waiting', to: 'dispatching', leaseSeconds: 60
      });
      if (!lease.ok || lease.value?.moved !== true) return; // another window has it, or it is no longer waiting
      const sm = consoleStore.sessionManagerOf(machine, cli);
      const target: ExecutionTarget = {
        desktopId, processId: cli.id, consoleSeq: row.seq, acceptId: row.requestId,
        ...(!machine.home && sm ? { shell: { sessionManagerId: sm, hostKey: machine.hostKey } } : {})
      };
      const sent = run(target, row.command, consoleStore.shellOf(cli, fallbackBash) === 'ps-bash');
      await tryRequest('desktop:consoleClaim', {
        consoleId: cli.id, acceptId: row.requestId, from: 'dispatching', to: sent ? 'started' : 'failed',
        ...(sent ? {} : { reason: 'couldnt-start' })
      });
      consoleUi.clearWaiting(cli.id, row.command);
    };
    const whenReady = () => {
      if (consoleStore.sessionManagerOf(machine, cli) || machine.home) { void go(); return true; }
      return false;
    };
    if (whenReady()) return;
    const off = consoleStore.onShellSettled(() => { if (whenReady()) off(); });
  }

  return {
    /**
     * Brings a CLI's daemon-held rows back into this window, once per CLI: waiting rows show and run when their
     * machine is up (old ones ask first), unknown ones ask to be checked, and the move stubs return.
     */
    async resume(cli: DesktopProcess, desktopId: string, run: Run, fallbackBash: boolean): Promise<void> {
      if (resumed.has(cli.id) || consoleStore.isUnsupported(cli.id)) return;
      resumed.add(cli.id);
      const read = await tryRequest<{ queue?: QueueRow[]; moves?: MoveRow[] }>('desktop:consoleRead', { consoleId: cli.id });
      if (!read.ok) { resumed.delete(cli.id); return; }
      const now = Date.now();
      for (const row of read.value.queue ?? []) {
        const action = restoredAction(row, now);
        const machine = consoleStore.machinesOf(cli).find((m) => m.hostKey === row.hostKey)?.label ?? row.hostKey;
        if (action === 'run') {
          consoleUi.noteWaiting(cli.id, machine, row.command);
          void dispatchRow(cli, desktopId, row, run, fallbackBash);
        } else if (action === 'ask') {
          consoleUi.noteWaiting(cli.id, machine, row.command, {
            question: `Still run? accepted ${agoText(Date.parse(row.createdAt), now)}`,
            actions: [
              { label: 'Run', run: () => void dispatchRow(cli, desktopId, row, run, fallbackBash) },
              {
                label: 'Cancel',
                run: () => {
                  consoleUi.clearWaiting(cli.id, row.command);
                  void tryRequest('desktop:consoleClaim', { consoleId: cli.id, acceptId: row.requestId, from: 'waiting', to: 'cancelled' });
                }
              }
            ]
          });
        } else if (action === 'unknown') {
          consoleUi.noteWaiting(cli.id, machine, row.command, {
            question: 'state unknown: it may have run',
            actions: [{
              label: 'Dismiss',
              run: () => {
                consoleUi.clearWaiting(cli.id, row.command);
                void tryRequest('desktop:consoleClaim', { consoleId: cli.id, acceptId: row.requestId, from: 'unknown', to: 'cancelled', reason: 'dismissed' });
              }
            }]
          });
        }
      }
      // Only running work is listed: a record an older window left marked ended goes, instead of coming back for good.
      const moves = read.value.moves ?? [];
      for (const m of moves) if (m.endedAt) void tryRequest('desktop:forgetConsoleMove', { daemonProcessId: m.daemonProcessId, consoleId: m.consoleId });
      consoleMoves.restore(moves.filter((m) => !m.endedAt).map((m): MoveStub => ({
        daemonProcessId: m.daemonProcessId,
        consoleId: m.consoleId,
        ...(m.executionId ? { executionId: m.executionId } : {}),
        ...(m.hostKey ? { hostKey: m.hostKey } : {}),
        ...(m.seq ? { seq: m.seq } : {}),
        name: m.name ?? 'terminal',
        place: { kind: m.place.kind, ...(m.place.desktopId ? { desktopId: m.place.desktopId } : {}) }
      })));
    },

    /** A moved terminal that exits leaves the console's live list, here and in the daemon's record. */
    trackExits(): () => void {
      unsubExit ??= on<{ processId?: string }>('process:exited', (p) => {
        if (p?.processId) consoleMoves.ended(p.processId);
      });
      return () => { unsubExit?.(); unsubExit = null; };
    },

    _reset(): void {
      resumed.clear();
      unsubExit?.();
      unsubExit = null;
    }
  };
}

export const consoleDispatch = createConsoleDispatch();
