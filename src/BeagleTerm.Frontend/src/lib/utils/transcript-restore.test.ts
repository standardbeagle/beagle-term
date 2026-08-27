import { describe, it, expect } from 'vitest';
import { rebuildExecutionsFromHistory, type HistoryEntryWire } from './transcript-restore';

/**
 * Rebuilding a PowerShell tab's transcript from the daemon's console history. The daemon
 * records Command / output / object / error / Complete entries tagged with an executionId
 * (SmRpcHandler); this pins the translation back into the Execution[] shape the terminal
 * renders — the reason a restored tab shows its history instead of a blank scrollback.
 */

let seq = 0;
function entry(kind: string, data: unknown, executionId?: string | null): HistoryEntryWire {
  return {
    id: `e${seq}`,
    seq: seq++,
    timestamp: new Date(1700000000000 + seq * 1000).toISOString(),
    kind,
    data,
    executionId
  };
}

describe('rebuildExecutionsFromHistory', () => {
  it('groups outputs under the command that produced them, in order', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      entry('command', 'Get-Process', 'x1'),
      entry('output', { content: 'proc list' }, 'x1'),
      entry('object', { rows: [1, 2] }, 'x1'),
      entry('complete', 0, 'x1'),
      entry('command', 'git push', 'x2'),
      entry('error', 'rejected', 'x2'),
      entry('complete', 1, 'x2')
    ], 'sm-1', 'sm-1');

    expect(rebuilt.map((e) => e.command)).toEqual(['Get-Process', 'git push']);

    const [first, second] = rebuilt;
    expect(first.outputs).toEqual([
      { type: 'text', block: { content: 'proc list' } },
      { type: 'object', data: { rows: [1, 2] } }
    ]);
    expect(first.exitCode).toBe(0);
    expect(first.endTime).toBeInstanceOf(Date);

    expect(second.outputs).toEqual([{ type: 'error', message: 'rejected' }]);
    expect(second.exitCode).toBe(1);
  });

  it('carries the session ids follow-up RPCs route by', () => {
    const [exec] = rebuildExecutionsFromHistory(
      [entry('command', 'ls', 'x1')], 'sm-9', 'sm-9');

    expect(exec.sessionId).toBe('sm-9');
    expect(exec.sessionManagerId).toBe('sm-9');
  });

  it('ignores entries outside any execution — job output is not the transcript', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      entry('output', { content: 'job chatter' }, null),
      entry('system', 'daemon note', undefined),
      entry('command', 'pwd', 'x1'),
      entry('complete', 0, 'x1')
    ], 'sm-1', 'sm-1');

    expect(rebuilt).toHaveLength(1);
    expect(rebuilt[0].outputs).toHaveLength(0);
  });

  it('drops orphans whose command entry was evicted from the bounded timeline', () => {
    // The daemon caps the console history; a long session can retain a tail of outputs whose
    // Command entry is gone. A command-less block is worse than no block.
    const rebuilt = rebuildExecutionsFromHistory([
      entry('output', { content: 'tail of something old' }, 'evicted'),
      entry('complete', 0, 'evicted'),
      entry('command', 'whoami', 'x1'),
      entry('complete', 0, 'x1')
    ], 'sm-1', 'sm-1');

    expect(rebuilt.map((e) => e.command)).toEqual(['whoami']);
  });

  it('closes an execution the reload cut off as cancelled, not as eternally running', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      entry('command', 'sleep 999', 'x1'),
      entry('output', { content: 'started' }, 'x1')
    ], 'sm-1', 'sm-1');

    expect(rebuilt[0].cancelled).toBe(true);
    expect(rebuilt[0].endTime).toBeUndefined();
  });
});
