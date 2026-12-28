import { describe, it, expect } from 'vitest';
import { CUT_OFF_NOTE, rebuildExecutionsFromHistory, isStillRunning, clearedThroughOf, clearedCommandsOf, clearedExecutionsOf, type HistoryEntryWire } from './transcript-restore';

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

  it('keeps what was typed beside the enhanced view that ran instead of it, and marks no other command', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      { ...entry('command', 'git status', 'x1'), enhanced: 'Git status view' },
      entry('complete', 0, 'x1'),
      { ...entry('command', 'git status', 'x2'), enhanced: null },
      entry('complete', 0, 'x2')
    ], 'sm-1', 'sm-1');
    expect(rebuilt.map((e) => [e.command, e.enhanced])).toEqual([
      ['git status', { title: 'Git status view' }],
      ['git status', undefined]
    ]);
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
    // The daemon appends an Error entry naming the restart and no Complete. Nothing failed, so the block
    // says it as information, and that the command was not run again.
    const cmd = entry('command', 'sleep 999', 'x');
    const err = entry('error', 'Interrupted: the session server restarted before this command finished.', 'x');
    const rebuilt = rebuildExecutionsFromHistory([cmd, err], 'sm-1', 'sm-1', { throughSeq: err.seq });

    expect(rebuilt[0].recovered).toBe(true);
    expect(rebuilt[0].cancelled).toBe(true);
    // Newest and without a Complete, but the daemon that ran it is gone: never "still running".
    expect(isStillRunning(rebuilt[0])).toBe(false);
    expect(rebuilt[0].cutOff).toBe(true);
    expect(rebuilt[0].outputs).toEqual([{ type: 'info', message: CUT_OFF_NOTE }]);
  });

  it('keeps what a cut-off command printed, its own errors included', () => {
    const cmd = entry('command', 'npm run build', 'x');
    const own = entry('error', 'Interrupted: my own words', 'x');
    const err = entry('error', 'Interrupted: the session server restarted before this command finished.', 'x');
    const [exec] = rebuildExecutionsFromHistory([cmd, own, err], 'sm-1', 'sm-1', { throughSeq: err.seq });
    expect(exec.outputs).toEqual([{ type: 'error', message: own.data }, { type: 'info', message: CUT_OFF_NOTE }]);
  });

  it('a command that ended before the restart is not cut off', () => {
    const rebuilt = rebuildExecutionsFromHistory(
      [entry('command', 'ls', 'x'), entry('complete', 0, 'x')], 'sm-1', 'sm-1', { throughSeq: 99_999 });
    expect(rebuilt[0].recovered).toBe(true);
    expect(rebuilt[0].cutOff).toBeUndefined();
  });
});

/**
 * A command whose program ran on a terminal of its own (`sm:terminal` — `./build.sh`, a bash-mode
 * line, htop). None of what it printed reached the timeline; the daemon records the terminal
 * (`terminal`) and, when it exits, its last screen as an output. Without either a reload showed
 * `$ ./build.sh` over an empty body, and a running one as a second block beside the terminal's.
 */
describe('rebuildExecutionsFromHistory — a command terminal', () => {
  it('shows a running command with its terminal inside it, attached, as it was live', () => {
    const [exec] = rebuildExecutionsFromHistory([
      entry('command', './build.sh', 'x1'),
      entry('terminal', { processId: 'term-1' }, 'x1')
    ], 'sm-1', 'sm-1');

    expect(isStillRunning(exec)).toBe(true);
    expect(exec.outputs).toEqual([{
      type: 'pty', command: './build.sh', args: [], attachSessionId: 'term-1', sessionManagerId: 'sm-1'
    }]);
  });

  it('shows an ended command with the screen its terminal ended on, not an empty body', () => {
    const [exec] = rebuildExecutionsFromHistory([
      entry('command', './build.sh', 'x1'),
      entry('terminal', { processId: 'term-1' }, 'x1'),
      entry('complete', 0, 'x1'),
      entry('output', { content: '[600/600] linking\nbuild ok', stream: 'stdout' }, 'x1')
    ], 'sm-1', 'sm-1');

    expect(exec.exitCode).toBe(0);
    // The terminal is gone with its command: nothing left to attach to.
    expect(exec.outputs).toEqual([
      { type: 'text', block: { content: '[600/600] linking\nbuild ok', stream: 'stdout' } }
    ]);
  });

  it('offers no terminal for a command superseded by a newer one', () => {
    const rebuilt = rebuildExecutionsFromHistory([
      entry('command', 'htop', 'x1'),
      entry('terminal', { processId: 'term-1' }, 'x1'),
      entry('command', 'ls', 'x2'),
      entry('complete', 0, 'x2')
    ], 'sm-1', 'sm-1');

    expect(rebuilt[0].cancelled).toBe(true);
    expect(rebuilt[0].outputs).toEqual([]);
  });

  it('ignores a terminal entry that names no process', () => {
    const [exec] = rebuildExecutionsFromHistory([
      entry('command', 'vim', 'x1'),
      entry('terminal', {}, 'x1'),
      entry('terminal', null, 'x1')
    ], 'sm-1', 'sm-1');

    expect(exec.outputs).toEqual([]);
  });
});

describe('a command the daemon kept only part of', () => {
  it('restores its rows under one marker that carries the final count', () => {
    const [exec] = rebuildExecutionsFromHistory([
      entry('command', 'ls', 'x1'),
      entry('object', { kind: 'file', columns: [{ name: 'Name' }] }, 'x1'),
      entry('object', { kind: 'file', columns: [{ name: 'Name' }] }, 'x1'),
      entry('truncated', { kept: 2 }, 'x1'),
      entry('truncated', { kept: 2, dropped: 8000 }, 'x1'),
      entry('complete', 0, 'x1'),
    ], 'sm-1', 'sm-1');

    expect(exec.outputs.map((o) => o.type)).toEqual(['object', 'object', 'info']);
    const info = exec.outputs[2] as { type: 'info'; message: string };
    expect(info.message).toContain('first 2 rows');
    expect(info.message).toContain('8,000 more were not kept');
  });

  it('says the rest are not kept while the command is still running', () => {
    const [exec] = rebuildExecutionsFromHistory([
      entry('command', 'ls -R /', 'x1'),
      entry('output', { content: 'a' }, 'x1'),
      entry('truncated', { kept: 1 }, 'x1'),
    ], 'sm-1', 'sm-1');

    expect(isStillRunning(exec)).toBe(true);
    expect((exec.outputs.at(-1) as { message: string }).message).toContain('The rest are not kept');
  });
});

/**
 * A clear is final. A current daemon has deleted what it covers; what an older one only marked is left out here, so it
 * does not come back — except a command still running, which a clear never touches.
 */
describe('rebuildExecutionsFromHistory with a clear an older host only marked', () => {
  it('leaves out what ran before the clear, and shows what ran after', () => {
    seq = 1;
    const entries = [
      entry('command', 'echo before', 'x1'),
      entry('complete', 0, 'x1'),
      entry('command', 'sleep 600', 'x2'),
      entry('system', { event: 'view-cleared' }, null),
      entry('command', 'echo after', 'x3')
    ];
    entries.push(entry('complete', 0, 'x3'));
    expect(rebuildExecutionsFromHistory(entries, 's', 's', null, entries[3].seq).map((e) => e.id)).toEqual(['x3']);
  });

  it('a command still running across the clear stays', () => {
    seq = 1;
    const entries = [
      entry('command', 'echo done', 'x1'),
      entry('complete', 0, 'x1'),
      entry('command', 'sleep 600', 'x2'),
      entry('system', { event: 'view-cleared' }, null)
    ];
    const rebuilt = rebuildExecutionsFromHistory(entries, 'sm-1', 'sm-1', null, entries[3].seq);
    expect(rebuilt.map((e) => e.id)).toEqual(['x2']);
    expect(isStillRunning(rebuilt[0])).toBe(true);
  });

  it('leaves out the outputs cleared one by one, and no other', () => {
    seq = 1;
    const entries = ['a', 'b'].flatMap((id) => [entry('command', id, id), entry('complete', 0, id)]);
    const rebuilt = rebuildExecutionsFromHistory(entries, 's', 's', null, 0, clearedExecutionsOf({ clearedExecutionIds: ['b', 7] }));
    expect(rebuilt.map((e) => e.id)).toEqual(['a']);
    expect(clearedExecutionsOf({}).size).toBe(0);
  });

  it('reads the commands a host kept, and none from an older one', () => {
    expect(clearedCommandsOf({ clearedCommands: ['ls', 3, 'make'] })).toEqual(['ls', 'make']);
    expect(clearedCommandsOf({})).toEqual([]);
  });

  it('clearedThroughOf reads only a positive number', () => {
    expect(clearedThroughOf({ clearedThroughSeq: 12 })).toBe(12);
    expect(clearedThroughOf({ clearedThroughSeq: 0 })).toBe(0);
    expect(clearedThroughOf({ clearedThroughSeq: null })).toBe(0);
    expect(clearedThroughOf({})).toBe(0);
    expect(clearedThroughOf(undefined)).toBe(0);
  });
});
