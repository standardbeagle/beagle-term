import type { Execution } from '$lib/types';

/** One block to render, and whether it is kept mounted out of sight. */
export interface RenderedExecution {
  execution: Execution;
  /** Belongs to a process that is not shown: mounted, hidden. */
  parked: boolean;
  /**
   * Where the block is drawn: `main` when the desktop shows one process, the owning process's id
   * when it shows a pane layout (each pane is one process), `parked` when hidden.
   */
  pane: string;
  /** The process that owns the block, so a layout can place it. */
  processId: string;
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
  visiblePanes: readonly string[] = []
): RenderedExecution[] {
  if (!foregroundProcessId) return [];
  // A layout is drawn only with two or more panes, the foreground among them (desktop-panes.ts).
  const laidOut = visiblePanes.length >= 2 && visiblePanes.includes(foregroundProcessId);
  const out: RenderedExecution[] = [];
  for (const id of processIds) {
    const executions = executionsOf(id) ?? [];
    if (laidOut ? visiblePanes.includes(id) : id === foregroundProcessId) {
      const pane = laidOut ? id : 'main';
      // A block a clear folded away is not drawn; the fold above the list brings it back
      // (utils/console-clear.ts). A clear never folds a live terminal, so nothing parked is lost.
      for (const execution of executions)
        if (!execution.clearedFromView) out.push({ execution, parked: false, pane, processId: id });
    } else {
      for (const execution of executions)
        if (hasLivePty(execution)) out.push({ execution, parked: true, pane: 'parked', processId: id });
    }
  }
  return out;
}
