import type { Execution } from '$lib/types';

/** One block to render, and whether it is kept mounted out of sight. */
export interface RenderedExecution {
  execution: Execution;
  /** Belongs to a process that is not in the foreground: mounted, hidden. */
  parked: boolean;
  /** Which side of a split this block sits on; `main` whenever the desktop is not split. */
  pane: 'main' | 'split' | 'parked';
  /** The process that owns the block, so a split can place it. */
  processId: string;
}

/**
 * The partner a split can hold: a process that still exists and is not the foreground one.
 * Anything else means the desktop is not split.
 */
export function effectiveSplit(
  processIds: readonly string[],
  foregroundProcessId: string | null,
  splitProcessId: string | null | undefined
): string | null {
  if (!foregroundProcessId || !splitProcessId || splitProcessId === foregroundProcessId) return null;
  return processIds.includes(splitProcessId) ? splitProcessId : null;
}

/**
 * Which pane a process shows in. Panes are positional (earlier process on the left) so focusing the
 * other one never swaps them, and a terminal is not remounted by a click.
 */
export function paneOf(processIds: readonly string[], foregroundProcessId: string, splitProcessId: string, processId: string): 'main' | 'split' {
  const first = processIds.indexOf(foregroundProcessId) <= processIds.indexOf(splitProcessId) ? foregroundProcessId : splitProcessId;
  return processId === first ? 'main' : 'split';
}

/** A block whose terminal is still running — the kind that is expensive to tear down and re-attach. */
export function hasLivePty(execution: Execution): boolean {
  return !execution.endTime && execution.outputs.some((o) => o.type === 'pty');
}

/**
 * What a desktop's Terminal mounts. The foreground process's blocks are shown; the other
 * processes keep only their LIVE terminals, parked.
 *
 * Switching the foreground used to unmount the old process's terminals and re-attach them on the
 * way back, which paints the server's screen snapshot over a program that was still drawing — a
 * full-screen TUI (claude, htop) flashed a redraw on every tab switch. A parked terminal is never
 * torn down, so a switch back is a CSS toggle plus a refit. Completed blocks are cheap to replay
 * from their saved screen and stay unmounted.
 *
 * Order follows the process order and a live terminal keeps its place whatever the foreground is,
 * so a switch moves no node that stays mounted.
 */
export function renderableExecutions(
  processIds: readonly string[],
  foregroundProcessId: string | null,
  executionsOf: (processId: string) => readonly Execution[] | undefined,
  splitProcessId: string | null = null
): RenderedExecution[] {
  if (!foregroundProcessId) return [];
  const split = effectiveSplit(processIds, foregroundProcessId, splitProcessId);
  const out: RenderedExecution[] = [];
  for (const id of processIds) {
    const executions = executionsOf(id) ?? [];
    if (id === foregroundProcessId || id === split) {
      const pane = split ? paneOf(processIds, foregroundProcessId, split, id) : 'main';
      for (const execution of executions) out.push({ execution, parked: false, pane, processId: id });
    } else {
      for (const execution of executions)
        if (hasLivePty(execution)) out.push({ execution, parked: true, pane: 'parked', processId: id });
    }
  }
  return out;
}
