/**
 * The CLI's list (docs/features/cli.md, Decision 2): one ordered feed of every shell's executions, where finished
 * output gets out of the way. Pure rules over executions; the daemon supplies the order (`consoleSeq`) and nothing
 * here consults a machine's clock.
 */
import type { Execution } from '../types/terminal';

/** Finished rows kept beyond the fold, on the far side of the oldest live item. */
export const EARLIER_FOLD_AFTER = 12;
/** A failed row keeps this many of its last output lines in view. */
export const FAILURE_TAIL_LINES = 3;

export interface RenderedRow {
  execution: Execution;
  parked: boolean;
  processId: string;
}

/**
 * Sorted by the daemon's `consoleSeq`. Executions without one (from before the upgrade, an older daemon, a system
 * row) keep their place relative to the others: the sort is stable, and a row without a seq takes the seq of the
 * nearest one before it.
 */
export function orderBySeq<T extends { execution: Execution }>(rows: T[]): T[] {
  let carried = 0;
  const keyed = rows.map((row, i) => {
    const seq = row.execution.consoleSeq;
    if (typeof seq === 'number' && seq > 0) carried = seq;
    return { row, i, seq: typeof seq === 'number' && seq > 0 ? seq : carried + 0.5 };
  });
  keyed.sort((a, b) => (a.seq - b.seq) || (a.i - b.i));
  return keyed.map((k) => k.row);
}

export function isFinished(e: Execution): boolean {
  return !!e.endTime;
}

export function isFailed(e: Execution): boolean {
  return isFinished(e) && typeof e.exitCode === 'number' && e.exitCode !== 0;
}

function lineTexts(e: Execution): string[] {
  const lines: string[] = [];
  for (const o of e.outputs) {
    const text = o.type === 'text' ? o.block.content : o.type === 'error' ? o.message : null;
    if (typeof text === 'string') for (const l of text.split(/\r?\n/)) if (l.trim()) lines.push(l);
  }
  return lines;
}

/** The last output line of a finished row (faint in its header), or ''. */
export function lastOutputLine(e: Execution): string {
  return lineTexts(e).at(-1) ?? '';
}

/** A failed row's tail: its last three lines, so the reason shows without a click. */
export function failureTail(e: Execution): string[] {
  return isFailed(e) ? lineTexts(e).slice(-FAILURE_TAIL_LINES) : [];
}

export interface ListPlan<T> {
  /** In display order: oldest first with the entry at the bottom, newest first with it at the top. */
  rows: T[];
  /** Folded under `▸ N earlier commands` (shown only when the user has not opened the fold). */
  earlier: T[];
  /** The commands among `earlier`: what the fold's label counts. */
  earlierCommands: number;
  /** Finished rows shown collapsed. */
  collapsed: Set<string>;
  /** Two or more machines: every row shows its machine. */
  machineColumn: boolean;
}

/**
 * The list's shape:
 * - a finished row collapses once a newer command has started, unless the user opened it; the newest finished one
 *   stays open until then. A message from the app (`Execution.notice`) is not a command;
 * - a failed row collapses like any other but keeps its tail (`failureTail`);
 * - past {@link EARLIER_FOLD_AFTER} finished commands on the far side of the oldest live one, the oldest go under the
 *   Earlier fold;
 * - nothing live is ever collapsed or folded.
 */
export function planList<T extends { execution: Execution }>(
  rows: T[],
  opts: { userOpened?: ReadonlySet<string>; entryAtTop?: boolean; earlierOpen?: boolean; machineOf?: (e: Execution) => string | undefined } = {}
): ListPlan<T> {
  const ordered = orderBySeq(rows);
  const userOpened = opts.userOpened ?? new Set<string>();
  const collapsed = new Set<string>();
  for (let i = 0; i < ordered.length; i++) {
    const e = ordered[i].execution;
    if (!isFinished(e) || userOpened.has(e.id)) continue;
    const newerStarted = ordered.slice(i + 1).some((r) => !r.execution.notice && !!r.execution.startTime);
    if (newerStarted) collapsed.add(e.id);
  }

  let earlier: T[] = [];
  let kept = ordered;
  if (!opts.earlierOpen) {
    const firstLive = ordered.findIndex((r) => !isFinished(r.execution));
    const head = firstLive < 0 ? ordered : ordered.slice(0, firstLive);
    const finishedHead = head.filter((r) => isFinished(r.execution));
    const commands = finishedHead.filter((r) => !r.execution.notice);
    if (commands.length > EARLIER_FOLD_AFTER) {
      const firstKept = finishedHead.indexOf(commands[commands.length - EARLIER_FOLD_AFTER]);
      const fold = new Set(finishedHead.slice(0, firstKept).map((r) => r.execution.id));
      earlier = ordered.filter((r) => fold.has(r.execution.id));
      kept = ordered.filter((r) => !fold.has(r.execution.id));
    }
  }

  const machines = new Set<string>();
  for (const r of ordered) machines.add(opts.machineOf?.(r.execution) ?? r.execution.hostKey ?? '');

  return {
    rows: opts.entryAtTop ? [...kept].reverse() : kept,
    earlier,
    earlierCommands: earlier.filter((r) => !r.execution.notice).length,
    collapsed,
    machineColumn: machines.size > 1
  };
}
