import { describe, it, expect } from 'vitest';
import { rebuildExecutionsFromHistory, isStillRunning, type HistoryEntryWire } from './transcript-restore';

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

  /**
   * The daemon writes a Complete for every way a command ends, so the newest command with none
   * is still running there — a page reload does not stop it. It stays open, under its own id,
   * with the output it has produced so far; marking it cancelled dropped everything after.
   */
  it('leaves the newest execution with no Complete open: it is still running on the daemon', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      entry('command', 'Get-Date', 'x0'),
      entry('complete', 0, 'x0'),
      entry('command', 'sleep 999', 'x1'),
      entry('output', { content: 'started' }, 'x1')
    ], 'sm-1', 'sm-1');

    expect(rebuilt.map(isStillRunning)).toEqual([false, true]);
    expect(rebuilt[1].id).toBe('x1');
    expect(rebuilt[1].cancelled).toBeUndefined();
    expect(rebuilt[1].endTime).toBeUndefined();
    expect(rebuilt[1].outputs).toEqual([{ type: 'text', block: { content: 'started' } }]);
  });

  it('closes an OLDER execution with no Complete as cancelled — only the newest can be running', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      entry('command', 'lost its complete', 'x0'),
      entry('command', 'sleep 999', 'x1')
    ], 'sm-1', 'sm-1');

    expect(rebuilt[0].cancelled).toBe(true);
    expect(isStillRunning(rebuilt[0])).toBe(false);
    expect(isStillRunning(rebuilt[1])).toBe(true);
  });

  /**
   * After a daemon restart the timeline is seeded from the previous daemon's transcript and the
   * reply names the cut (`recovered.throughSeq`). Executions whose command lies at or before it
   * ran on a runspace that no longer exists; the block renders them with a marker so a command
   * from before the restart is never mistaken for one this daemon ran.
   */
  it('marks executions at or before the recovery cut, and only those', () => {
    const before = entry('command', 'Get-Date', 'old');
    const beforeDone = entry('complete', 0, 'old');
    const after = entry('command', 'whoami', 'new');
    const afterDone = entry('complete', 0, 'new');

    const rebuilt = rebuildExecutionsFromHistory(
      [before, beforeDone, after, afterDone], 'sm-1', 'sm-1',
      { throughSeq: beforeDone.seq, previousDaemonInstanceId: 'd-1' }
    );

    expect(rebuilt.map((e) => [e.command, e.recovered ?? false])).toEqual([
      ['Get-Date', true],
      ['whoami', false]
    ]);
    // A recovered command keeps its own outcome: it finished, on the daemon that is gone.
    expect(rebuilt[0].exitCode).toBe(0);
    expect(rebuilt[0].cancelled).toBeUndefined();
  });

  it('marks nothing when the reply carries no recovery', () => {
    const rebuilt = rebuildExecutionsFromHistory(
      [entry('command', 'ls', 'x'), entry('complete', 0, 'x')], 'sm-1', 'sm-1', null
    );
    expect(rebuilt[0].recovered).toBeUndefined();
  });

  it('closes a recovered execution the previous daemon died under as cancelled', () => {
    // The daemon appends an Error entry naming the restart and no Complete; the rebuild keeps
    // the error visible and the outcome honest.
    const cmd = entry('command', 'sleep 999', 'x');
    const err = entry('error', 'Interrupted: the session server restarted before this command finished.', 'x');
    const rebuilt = rebuildExecutionsFromHistory([cmd, err], 'sm-1', 'sm-1', { throughSeq: err.seq });

    expect(rebuilt[0].recovered).toBe(true);
    expect(rebuilt[0].cancelled).toBe(true);
    // Newest and without a Complete, but the daemon that ran it is gone: never "still running".
    expect(isStillRunning(rebuilt[0])).toBe(false);
    expect(rebuilt[0].outputs).toEqual([{ type: 'error', message: err.data }]);
  });
});
