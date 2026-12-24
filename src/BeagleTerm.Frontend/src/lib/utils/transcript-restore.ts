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
import { count } from '$lib/utils/formats.svelte';
import type { Execution, TerminalOutput } from '$lib/types';
import { appendCappedOutputs } from '$lib/stores/execution-output-cap';
import { coalesceText } from '$lib/stores/text-coalesce';
import { endExecution } from '$lib/stores/desktop-shared';

/** One entry of the daemon's `sm:history` reply. */
export interface HistoryEntryWire {
  id: string;
  seq: number;
  timestamp: string;
  kind: string;
  data?: unknown;
  executionId?: string | null;
  /** On a CLI command: its place in the CLI's order (docs/features/cli.md). */
  consoleSeq?: number | null;
  /** On a command: the title of the enhanced view that ran instead of it (docs/features/enhanced-commands.md). */
  enhanced?: string | null;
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
  /**
   * The commands a stop or replace of the session server cut off, with the daemon's verdict (the shutdown ledger):
   * `rerun` ones are run again by the window, naming the cut-off run (`sm:exec {rerunOf}`).
   */
  rerun?: Array<{ executionId: string; command: string; rerun: boolean; why?: string }> | null;
}

/**
 * The commands the daemon said to run again after a replace, in the order they ran. Only what it said: an interactive
 * command, a deploy or a push, or one with `BEAGLE_AUTO_RESTART=off` comes back as its interrupted block and no more.
 */
export function rerunsOf(recovery?: HistoryRecoveryWire | null): Array<{ executionId: string; command: string }> {
  const rows = Array.isArray(recovery?.rerun) ? recovery!.rerun! : [];
  return rows
    .filter((r) => r && r.rerun === true && typeof r.executionId === 'string' && r.executionId
      && typeof r.command === 'string' && r.command.trim() !== '')
    .map((r) => ({ executionId: r.executionId, command: r.command }));
}

/**
 * The seq of an older window's (or an older daemon's) last clear, from an `sm:history` reply (`clearedThroughSeq`); 0 when
 * there is none. A clear is final: finished executions whose command came before it are left out. A current daemon deletes
 * them (`sm:clear-output`) and has nothing to name.
 */
export function clearedThroughOf(reply: { clearedThroughSeq?: number | null } | null | undefined): number {
  const seq = reply?.clearedThroughSeq;
  return typeof seq === 'number' && Number.isFinite(seq) && seq > 0 ? seq : 0;
}

/** The commands whose output was cleared on that host (`clearedCommands`), for recall; none from an older one. */
export function clearedCommandsOf(reply: { clearedCommands?: unknown } | null | undefined): string[] {
  const commands = reply?.clearedCommands;
  return Array.isArray(commands) ? commands.filter((c): c is string => typeof c === 'string') : [];
}

/** The outputs the user cleared one by one, from an `sm:history` reply; none from a host that predates it. */
export function clearedExecutionsOf(reply: { clearedExecutionIds?: unknown } | null | undefined): ReadonlySet<string> {
  const ids = reply?.clearedExecutionIds;
  return new Set(Array.isArray(ids) ? ids.filter((id): id is string => typeof id === 'string') : []);
}

export function rebuildExecutionsFromHistory(
  entries: HistoryEntryWire[],
  sessionId: string,
  sessionManagerId: string,
  recovery?: HistoryRecoveryWire | null,
  clearedThroughSeq = 0,
  clearedExecutionIds: ReadonlySet<string> = new Set()
): Execution[] {
  const executions: Execution[] = [];
  const byId = new Map<string, Execution>();
  // Executions whose Command entry came before the user's last clear (sm:mark-cleared), or cleared by name.
  const beforeClear = new Set<Execution>();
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
        outputs: [],
        ...(typeof entry.consoleSeq === 'number' && entry.consoleSeq > 0 ? { consoleSeq: entry.consoleSeq } : {}),
        ...(entry.enhanced ? { enhanced: { title: entry.enhanced } } : {})
      };
      // Marked at the command, which is what the user reads: the daemon that ran this is gone,
      // and its outputs below are a record, not a live stream.
      if (entry.seq <= recoveredThrough) exec.recovered = true;
      if (entry.seq < clearedThroughSeq || clearedExecutionIds.has(execId)) beforeClear.add(exec);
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
      case 'terminal': {
        // A program of this command ran on a terminal of its own (`sm:terminal`), and everything it
        // printed went there. While the command runs, the block shows that terminal, attached, as it
        // did live; once it ended the terminal is gone, and the daemon appended its last screen as
        // an output entry, which is what the block shows instead (dropped below).
        const processId = (entry.data as { processId?: unknown } | null)?.processId;
        if (typeof processId !== 'string' || !processId) break;
        if (exec.outputs.some((o) => o.type === 'pty' && o.attachSessionId === processId)) break;
        exec.outputs.push({
          type: 'pty', command: exec.command, args: [], attachSessionId: processId, sessionManagerId
        } as TerminalOutput);
        break;
      }
      case 'truncated': {
        // The daemon keeps a bounded number of rows per command (ConsoleHistoryBudget.MaxRowsPerExecution):
        // the block was shown whole live, and a reload brings back its first rows. Said once per block,
        // updated by the final count the daemon writes ahead of the Complete.
        const message = truncatedMessage(entry.data);
        const marker = exec.outputs.find((o) => o.type === 'info' && truncatedMarkers.has(o));
        if (marker && marker.type === 'info') marker.message = message;
        else {
          const info: TerminalOutput = { type: 'info', message };
          truncatedMarkers.add(info);
          exec.outputs.push(info);
        }
        break;
      }
      case 'complete':
        // A replay, not a transition: the block takes its recorded end, the turn index is untouched.
        endExecution(exec, {
          exit: typeof entry.data === 'number' ? entry.data : Number(entry.data ?? 0),
          endTime: new Date(entry.timestamp),
          reason: 'complete',
          hydrating: true
        });
        break;
    }
  }

  // An execution with a start and no Complete is one of two opposite things.
  //
  // STILL RUNNING: the daemon writes a Complete for every way a command ends — success, error,
  // cancel — so on a live manager the missing Complete means the command has not ended. A manager
  // runs one command at a time, so that can only be the newest one. The reload did not touch it:
  // the manager kept its id through the reattach and its notifications follow the reattached
  // client, so the rest of its output and its completion are still coming, under this same id.
  // It is left open (`isStillRunning`) for the caller to bind as a live execution. Closing it as
  // cancelled dropped that output and left Ctrl+C with nothing to name.
  //
  // CUT OFF: the daemon that ran it is gone (`recovered` — the restart path appends an Error and
  // no Complete), or it is an older block that cannot be the running one. Nothing will ever
  // finish those, and an unset endTime would be an eternal spinner, so they close as interrupted.
  const newest = executions.at(-1);
  for (const exec of executions) {
    // The same bound live output is held to (execution-output-cap.ts): the daemon's timeline is
    // capped by entries, not by what one entry holds.
    exec.outputs = appendCappedOutputs([], coalesceText(exec.outputs));
    if (exec.endTime === undefined && !(exec === newest && !exec.recovered)) exec.cancelled = true;
    // A command's terminal closes with the command: an ended one has no terminal to attach to, and
    // its last screen (when the daemon kept one) is already among the outputs as text.
    if (!isStillRunning(exec)) exec.outputs = exec.outputs.filter((o) => o.type !== 'pty');
  }

  // Cleared output does not come back (console-clear.ts). One still running stays: a clear never touches live work.
  return beforeClear.size === 0 ? executions : executions.filter((e) => !beforeClear.has(e) || isStillRunning(e));
}

const truncatedMarkers = new WeakSet<TerminalOutput>();

/** The line a block restored without all of its rows shows, from a `truncated` entry's `{ kept, dropped? }`. */
export function truncatedMessage(data: unknown): string {
  const d = (data ?? {}) as { kept?: unknown; dropped?: unknown };
  const kept = typeof d.kept === 'number' ? count(d.kept) : 'some';
  const dropped = typeof d.dropped === 'number' && d.dropped > 0 ? `${count(d.dropped)} more` : 'The rest';
  return `Restored from the session history, which keeps the first ${kept} rows of a command. ${dropped} ` +
    `${typeof d.dropped === 'number' ? 'were' : 'are'} not kept — run it again to see them all.`;
}

/**
 * True for the execution a rebuild left open because its command is still running on the daemon
 * (see the end of {@link rebuildExecutionsFromHistory}). The caller owes it a live binding: the
 * route its `sm:output` / `sm:complete` take, and a place among the process's active executions
 * so an interrupt can reach it.
 */
export function isStillRunning(exec: Execution): boolean {
  return exec.endTime === undefined && !exec.cancelled;
}
