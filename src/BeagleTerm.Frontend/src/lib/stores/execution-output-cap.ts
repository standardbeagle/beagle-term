/**
 * The bound on one execution's output, by count AND by size.
 *
 * An execution kept up to {@link MAX_OUTPUTS} output records and nothing bounded what one record
 * held: a single `cat` of a large log arrives as a handful of text blocks of megabytes each, and a
 * command streaming long lines fills ten thousand records with far more than ten thousand lines'
 * worth. Under the tmux model a process's transcript lives for days (up to MAX_EXECUTIONS blocks of
 * it), so the size was the unbounded part.
 *
 * Two rules, both oldest-first:
 *  - one record larger than {@link MAX_SINGLE_OUTPUT_CHARS} keeps its TAIL behind a marker line —
 *    the end of a dump is what a user reads;
 *  - an execution larger than {@link MAX_OUTPUT_CHARS} drops whole records from its head, as the
 *    count cap always has. A `pty` record is never dropped: it is what binds a block to its live
 *    terminal (`attachSessionId`), not output.
 *
 * Size is counted in string characters; an object record is counted at a fixed weight rather than
 * serialised (the count cap bounds those). Each output array's total is remembered, so appending a
 * flush costs the flush, not a re-count of the history before it.
 */
import { count } from '$lib/utils/formats.svelte';
import type { TerminalOutput } from '$lib/types';

export const MAX_OUTPUTS = 10_000;
export const MAX_OUTPUT_CHARS = 8_000_000;
export const MAX_SINGLE_OUTPUT_CHARS = 2_000_000;
const OBJECT_WEIGHT = 512;

export interface OutputLimits {
  maxOutputs?: number;
  maxChars?: number;
  maxSingleChars?: number;
}

const totals = new WeakMap<readonly TerminalOutput[], number>();

function textOf(o: TerminalOutput): string | null {
  switch (o.type) {
    case 'text': return typeof o.block?.content === 'string' ? o.block.content : null;
    case 'error':
    case 'info': return typeof o.message === 'string' ? o.message : null;
    case 'ai-response': return typeof o.content === 'string' ? o.content : null;
    default: return null;
  }
}

/** What one record counts against {@link MAX_OUTPUT_CHARS}. */
export function outputWeight(o: TerminalOutput): number {
  if (o.type === 'object') return OBJECT_WEIGHT;
  if (o.type === 'pty') return 0;
  return textOf(o)?.length ?? 0;
}

/** What an execution's output counts against {@link MAX_OUTPUT_CHARS}. */
export function totalOf(outputs: readonly TerminalOutput[]): number {
  const known = totals.get(outputs);
  if (known !== undefined) return known;
  let sum = 0;
  for (const o of outputs) sum += outputWeight(o);
  totals.set(outputs, sum);
  return sum;
}

/** A record over the single-record ceiling, cut to its tail behind a marker; others unchanged. */
export function truncateOutput(o: TerminalOutput, maxChars = MAX_SINGLE_OUTPUT_CHARS): TerminalOutput {
  const text = textOf(o);
  if (text === null || text.length <= maxChars) return o;
  const cut = text.length - maxChars;
  const kept = `[… ${count(cut)} earlier characters of this output were trimmed]\n${text.slice(cut)}`;
  switch (o.type) {
    case 'text': return { ...o, block: { ...o.block, content: kept } };
    case 'error':
    case 'info': return { ...o, message: kept };
    case 'ai-response': return { ...o, content: kept };
    default: return o;
  }
}

/** `existing` followed by `items`, within the limits. Never mutates `existing`. */
export function appendCappedOutputs(
  existing: readonly TerminalOutput[],
  items: readonly TerminalOutput[],
  limits: OutputLimits = {}
): TerminalOutput[] {
  const maxOutputs = limits.maxOutputs ?? MAX_OUTPUTS;
  const maxChars = limits.maxChars ?? MAX_OUTPUT_CHARS;
  const maxSingle = limits.maxSingleChars ?? MAX_SINGLE_OUTPUT_CHARS;

  let total = totalOf(existing);
  const added = items.map((o) => truncateOutput(o, maxSingle));
  for (const o of added) total += outputWeight(o);
  let next: TerminalOutput[] = [...existing, ...added];

  if (next.length > maxOutputs || total > maxChars) {
    let excessCount = next.length - maxOutputs;
    // Oldest first; the newest record always stays, and so does every `pty` record.
    const last = next.length - 1;
    const out: TerminalOutput[] = [];
    for (let i = 0; i < next.length; i++) {
      const o = next[i];
      const over = excessCount > 0 || total > maxChars;
      if (over && i < last && o.type !== 'pty') {
        excessCount--;
        total -= outputWeight(o);
        continue;
      }
      out.push(o);
    }
    next = out;
  }

  totals.set(next, total);
  return next;
}
