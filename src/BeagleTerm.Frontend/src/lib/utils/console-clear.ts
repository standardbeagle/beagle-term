/**
 * What `clear`, `cls`, `Clear-Host`, Ctrl+L and one block's Clear do to a console: finished output is removed for good.
 *
 * It is gone from the page and from its host (`sm:clear-output`: the daemon deletes it from its history and transcript),
 * so no reload, reattach, restart or other window shows it again. Only output goes: the commands stay for recall (the
 * shell's own history file, and `clearedCommands` for another machine's), and what still runs is never touched. A live
 * inline terminal goes to the dock first, still running (execution-clear.ts `clearTranscript`); a command running or
 * queued on the shell, or a terminal that has not started, stays where it is.
 *
 * Pure: the store decides when, and owns the state it changes.
 */
import type { Execution } from '$lib/types';

/** Whether a block stays through a clear. */
export function keepsThroughClear(
  execution: Execution,
  facts: { holdsLiveInlinePty: boolean; clearBlockId?: string }
): boolean {
  // The `clear` block itself goes even though it has not finished yet: the clear is what it does.
  if (facts.clearBlockId && execution.id === facts.clearBlockId) return false;
  // Running, or queued and not yet started: work the user may still need to see or stop.
  // One a restart or a cancel cut off has no end time and never will: it is finished.
  if (!execution.endTime && !execution.cancelled) return true;
  // An ended block can still be holding a live terminal (a restored one not yet re-bound).
  return facts.holdsLiveInlinePty;
}

/** A command whose output was cleared, on the machine it ran on (absent: the console's own). */
export interface ClearedCommand {
  command: string;
  hostKey?: string;
}

/** The most cleared commands a console keeps for recall; its daemon keeps as many (`MaxClearedCommands`). */
export const MAX_CLEARED_COMMANDS = 500;

/** `kept` with the commands of `removed` blocks after it: no repeats of the one before, oldest dropped past the bound. */
export function withClearedCommands(kept: readonly ClearedCommand[], removed: readonly ClearedCommand[]): ClearedCommand[] {
  const out = [...kept];
  for (const { command, hostKey } of removed) {
    const last = out.at(-1);
    if (!command.trim() || (last?.command === command && last.hostKey === hostKey)) continue;
    out.push(hostKey ? { command, hostKey } : { command });
  }
  return out.slice(-MAX_CLEARED_COMMANDS);
}
