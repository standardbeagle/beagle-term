import type { TerminalOutput, ObjectData } from '$lib/types';
import type { ConnectFailed } from '$lib/types/terminal';
import { recordOf } from '$lib/utils/copy-on-write';

/**
 * An execution's outputs as the groups its block renders: consecutive objects of one kind and shape (with columns or
 * without) as one table, everything else one group per record.
 *
 * `key` is the group's identity for the keyed {#each}, and it must survive three things:
 *  - an append: an existing group keeps its key when a later one is added (without a key, Svelte retyped the item in
 *    place and an appended group after a PTY destroyed the InlinePtyTerminal and its live session view);
 *  - the cap dropping records from the HEAD (execution-output-cap.ts). Keys used to be the index of the group's first
 *    record, so past MAX_OUTPUTS every flush renamed every group: each of 10,000 lines was re-parsed and its DOM
 *    replaced once a frame, and 30,000 lines of output never finished drawing (>300 s; 10,000 took 3.6 s);
 *  - a write to the record itself. The store writes copy-on-write, so the record comes back as a new object
 *    (`recordOf`). Keyed on the object, a terminal got a new key when its spawn was answered and its process id and
 *    directory were stamped on it: the terminal just built was destroyed and a second one built in its place.
 *
 * So a key belongs to a RECORD, minted the first time the record is grouped and kept with it (a WeakMap, so a
 * remount after a desktop switch finds the same keys, and a listing its remembered view mode). An object group takes
 * the key its records were stamped with: when the cap drops the group's first record, the next one still carries the
 * group's key, so the table is updated rather than remounted.
 */
export type OutputGroup = { key: string } & (
  | { type: 'text'; block: TerminalOutput & { type: 'text' } }
  | { type: 'objects'; objects: ObjectData[] }
  | { type: 'error'; message: string; connectFailed?: ConnectFailed }
  | { type: 'info'; message: string; startAgain?: Extract<TerminalOutput, { type: 'info' }>['startAgain']; runAgain?: string }
  | { type: 'pty'; command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string; cwd?: string; cwdOf?: string; respawnOf?: string; continueOf?: string; fromCommand?: boolean }
  | { type: 'ai-response'; output: TerminalOutput & { type: 'ai-response' } }
  | { type: 'prompt'; promptId: string }
);

/** By record, not by object: see `recordOf`. */
const recordKeys = new WeakMap<object, string>();
let nextKey = 0;

function keyOf(output: TerminalOutput, prefix: string): string {
  let key = recordKeys.get(recordOf(output));
  if (key === undefined) {
    key = `${prefix}:${nextKey++}`;
    recordKeys.set(recordOf(output), key);
  }
  return key;
}

const groupCache = new WeakMap<readonly TerminalOutput[], OutputGroup[]>();

export function groupOutputs(outputs: readonly TerminalOutput[]): OutputGroup[] {
  const cached = groupCache.get(outputs);
  if (cached) return cached;

  const groups: OutputGroup[] = [];
  let run: TerminalOutput[] = [];
  let runKind: string | null = null;

  function flushObjects() {
    if (run.length === 0) return;
    // The run's key: what its first record was stamped with as part of this run, else a new one. Every record of the
    // run is stamped, so the key outlives the record that minted it.
    const key = keyOf(run[0], 'objects');
    for (let j = 1; j < run.length; j++) {
      const record = recordOf(run[j]);
      if (!recordKeys.has(record)) recordKeys.set(record, key);
    }
    groups.push({ key, type: 'objects', objects: run.map((o) => (o as TerminalOutput & { type: 'object' }).data) });
    run = [];
    runKind = null;
  }

  for (const output of outputs) {
    if (output.type === 'object') {
      // One table per run of one kind and one shape. Rows without columns (a PSCustomObject, a hashtable) used to be
      // a group EACH, so 5,000 of them were 5,000 ObjectTables, each with its own subscriptions and row actions.
      const shape = `${output.data.kind}|${output.data.columns?.length ? 'table' : 'list'}`;
      if (runKind !== null && runKind !== shape) flushObjects();
      run.push(output);
      runKind = shape;
    } else if (output.type === 'pty') {
      flushObjects();
      groups.push({
        key: keyOf(output, 'pty'),
        type: 'pty',
        command: output.command,
        args: output.args,
        psSessionId: output.psSessionId,
        attachSessionId: output.attachSessionId,
        sessionManagerId: output.sessionManagerId,
        cwd: output.cwd,
        ...(output.respawnOf ? { respawnOf: output.respawnOf } : {}),
        ...(output.continueOf ? { continueOf: output.continueOf } : {}),
        ...(output.cwdOf ? { cwdOf: output.cwdOf } : {}),
        ...(output.fromCommand ? { fromCommand: true } : {})
      });
    } else {
      flushObjects();
      if (output.type === 'text') groups.push({ key: keyOf(output, 'text'), type: 'text', block: output });
      else if (output.type === 'error') groups.push({ key: keyOf(output, 'error'), type: 'error', message: output.message,
        ...(output.connectFailed ? { connectFailed: output.connectFailed } : {}) });
      else if (output.type === 'info') groups.push({ key: keyOf(output, 'info'), type: 'info', message: output.message,
        ...(output.startAgain ? { startAgain: output.startAgain } : {}), ...(output.runAgain ? { runAgain: output.runAgain } : {}) });
      else if (output.type === 'ai-response') groups.push({ key: keyOf(output, 'ai-response'), type: 'ai-response', output });
      else if (output.type === 'prompt') groups.push({ key: keyOf(output, 'prompt'), type: 'prompt', promptId: output.promptId });
    }
  }
  flushObjects();

  // Skip caching while an ai-response is still streaming — its content is mutated in place and the cache would serve
  // stale data.
  if (!groups.some((g) => g.type === 'ai-response' && !g.output.done)) groupCache.set(outputs, groups);
  return groups;
}
