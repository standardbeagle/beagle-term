/**
 * What `clear`, `cls`, `Clear-Host` and Ctrl+L do to a console: clear the VIEW, as a shell does.
 *
 * They used to remove every block, end the inline terminal any of them still ran, and rewrite the
 * daemon's console transcript to the running commands alone — so a reflex Ctrl+L killed a running
 * claude and deleted the record of everything that had run. A shell's `clear` does none of that:
 * the programs keep running and the scrollback is still there.
 *
 * Now a clear FOLDS blocks (`Execution.clearedFromView`) and removes nothing. What is still going
 * is never hidden: a live inline terminal (a `top`, a `claude`) goes to the dock first, as Ctrl+Shift+D
 * sends it (execution-actions `clearTranscript`), and what cannot be docked — a command running or queued
 * on the shell, a terminal that has not started — stays where it is. The
 * folded blocks come back from the "earlier" fold above the list. The daemon is told where the line
 * is (`sm:mark-cleared`) so a reload opens folded at the same place; its transcript keeps every entry.
 *
 * Pure: the store decides when, and owns the state it changes.
 */
import type { Execution } from '$lib/types';

/** Whether a block stays on screen through a clear. */
export function keepsThroughClear(
  execution: Execution,
  facts: { holdsLiveInlinePty: boolean; clearBlockId?: string }
): boolean {
  // The `clear` block itself goes even though it has not finished yet: the clear is what it does.
  if (facts.clearBlockId && execution.id === facts.clearBlockId) return false;
  // Running, or queued and not yet started: work the user may still need to see or stop.
  if (!execution.endTime) return true;
  // An ended block can still be holding a live terminal (a restored one not yet re-bound).
  return facts.holdsLiveInlinePty;
}

/**
 * Folds the blocks a clear takes away, in place. Returns how many it folded. A block already folded
 * stays folded; a block kept now is folded by a later clear once it has ended.
 */
export function foldForClear(
  executions: Execution[],
  holdsLiveInlinePty: (executionId: string) => boolean,
  clearBlockId?: string
): number {
  let folded = 0;
  for (const execution of executions) {
    if (execution.clearedFromView) continue;
    if (keepsThroughClear(execution, { holdsLiveInlinePty: holdsLiveInlinePty(execution.id), clearBlockId })) continue;
    execution.clearedFromView = true;
    folded++;
  }
  return folded;
}

/** Opens the fold: every block a clear took away is shown again. Returns how many came back. */
export function unfoldCleared(executions: Execution[]): number {
  let shown = 0;
  for (const execution of executions) {
    if (!execution.clearedFromView) continue;
    delete execution.clearedFromView;
    shown++;
  }
  return shown;
}

/** How many blocks a clear has folded away. */
export function clearedCount(executions: readonly Execution[]): number {
  let n = 0;
  for (const execution of executions) if (execution.clearedFromView) n++;
  return n;
}
