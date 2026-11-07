import type { Execution } from '$lib/types';

/** One block to render, and whether it is kept mounted out of sight. */
export interface RenderedExecution {
  execution: Execution;
  /** Belongs to a process that is not in the foreground: mounted, hidden. */
  parked: boolean;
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
  executionsOf: (processId: string) => readonly Execution[] | undefined
): RenderedExecution[] {
  if (!foregroundProcessId) return [];
  const out: RenderedExecution[] = [];
  for (const id of processIds) {
    const executions = executionsOf(id) ?? [];
    if (id === foregroundProcessId) {
      for (const execution of executions) out.push({ execution, parked: false });
    } else {
      for (const execution of executions) if (hasLivePty(execution)) out.push({ execution, parked: true });
    }
  }
  return out;
}
