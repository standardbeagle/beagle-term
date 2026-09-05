/**
 * Rebuilds a PowerShell tab's execution transcript from the daemon's console history.
 *
 * The daemon records every execution into the session's console timeline — a Command entry at
 * dispatch, the streamed output/object/error entries tagged with the executionId, and a Complete
 * entry with the exit code (see SmRpcHandler / ConsoleProcess). After a reload the runspace is
 * reattached with its variables intact, but the GUI's transcript started empty: the record of
 * what ran and what it printed existed only server-side. This is the translation from that
 * timeline back into the `Execution[]` shape the terminal renders, so a restored tab shows its
 * history instead of a blank scrollback above a live prompt.
 *
 * Pure — the store decides when to ask and where to put the result.
 */
import type { Execution, TerminalOutput } from '$lib/types';

/** One entry of the daemon's `sm:history` reply. */
export interface HistoryEntryWire {
  id: string;
  seq: number;
  timestamp: string;
  kind: string;
  data?: unknown;
  executionId?: string | null;
}

/**
 * The daemon's statement that the timeline was seeded from a previous daemon's transcript.
 * `throughSeq` is the last recovered entry: a command at or below it ran before the restart.
 */
export interface HistoryRecoveryWire {
  previousDaemonInstanceId?: string | null;
  lastActivity?: string;
  at?: string;
  throughSeq: number;
  entries?: number;
}

export function rebuildExecutionsFromHistory(
  entries: HistoryEntryWire[],
  sessionId: string,
  sessionManagerId: string,
  recovery?: HistoryRecoveryWire | null
): Execution[] {
  const executions: Execution[] = [];
  const byId = new Map<string, Execution>();
  const recoveredThrough = recovery?.throughSeq ?? -1;

  for (const entry of entries) {
    const execId = entry.executionId;
    // Entries outside any execution — job output, system messages — belong to the old console
    // timeline, not to a command the user typed. They are not part of the transcript.
    if (!execId) continue;

    if (entry.kind === 'command') {
      const exec: Execution = {
        id: execId,
        command: typeof entry.data === 'string' ? entry.data : String(entry.data ?? ''),
        sessionId,
        sessionManagerId,
        startTime: new Date(entry.timestamp),
        outputs: []
      };
      // Marked at the command, which is what the user reads: the daemon that ran this is gone,
      // and its outputs below are a record, not a live stream.
      if (entry.seq <= recoveredThrough) exec.recovered = true;
      byId.set(execId, exec);
      executions.push(exec);
      continue;
    }

    const exec = byId.get(execId);
    // An orphan (its Command entry was evicted from the bounded timeline, or a queued
    // execution was cancelled before it started) groups nothing; dropping it beats rendering
    // a command-less block.
    if (!exec) continue;

    switch (entry.kind) {
      case 'output':
        exec.outputs.push({ type: 'text', block: entry.data } as TerminalOutput);
        break;
      case 'object':
        exec.outputs.push({ type: 'object', data: entry.data } as TerminalOutput);
        break;
      case 'error':
        exec.outputs.push({ type: 'error', message: String(entry.data ?? '') });
        break;
      case 'complete':
        exec.endTime = new Date(entry.timestamp);
        exec.exitCode = typeof entry.data === 'number' ? entry.data : Number(entry.data ?? 0);
        break;
    }
  }

  // An execution with a start and no Complete was cut off by the reload (or is still running on
  // the daemon under a client that no longer exists). Leaving endTime unset would render an
  // eternal spinner for work nothing is streaming to us, so close it visibly as interrupted.
  for (const exec of executions) {
    if (exec.endTime === undefined) {
      exec.cancelled = true;
    }
  }

  return executions;
}
