import { describe, it, expect, beforeEach } from 'vitest';
import { createTurnIndex, type TurnEnded, type TurnIndex } from './turn-index.svelte';

/** The index on its own: each transition of SPEC 2.5, and what it fires. */

let index: TurnIndex;
let ended: TurnEnded[];

const pending = (id: string, processId = 'p1', desktopId = 'd1') =>
  index.pending({ executionId: id, processId, desktopId, command: 'cmd', startedAt: 100, pty: false });

beforeEach(() => {
  index = createTurnIndex();
  ended = [];
  index.onEnded((e) => ended.push(e));
});

describe('turn index', () => {
  it('pending -> started renames under the work key; finished ends once', () => {
    pending('pending-1');
    expect(index.byExecutionId('pending-1')?.workKey).toBeUndefined();

    index.started('pending-1', 'x-1', 200);
    expect(index.byExecutionId('pending-1')).toBeUndefined();
    expect(index.byWorkKey('cmd:p1:x-1')).toMatchObject({ executionId: 'x-1', startedAt: 200 });
    expect(index.forDesktop('d1')).toHaveLength(1);

    expect(index.finished('x-1', { exit: 0, reason: 'complete' })).toBeDefined();
    expect(index.finished('x-1', { exit: 0, reason: 'complete' })).toBeUndefined();
    expect(ended).toHaveLength(1);
    expect(ended[0].producesReturn).toBe(true);
    expect(index.forDesktop('d1')).toEqual([]);
  });

  it('a start with no pending row needs an origin, and is created once', () => {
    index.started(undefined, 'x-2', 300);
    expect(index.all()).toEqual([]);
    const origin = { processId: 'p1', desktopId: 'd1', command: 'ls' };
    index.started(undefined, 'x-2', 300, origin);
    index.started(undefined, 'x-2', 300, origin);
    expect(index.all()).toHaveLength(1);
    expect(index.byWorkKey('cmd:p1:x-2')).toMatchObject({ command: 'ls', startedAt: 300 });
  });

  it('dropped removes without an ending', () => {
    pending('pending-1');
    index.dropped('pending-1');
    expect(index.all()).toEqual([]);
    expect(ended).toEqual([]);
  });

  it('pending -> replaced by a PTY block -> bound keeps the turn and its start', () => {
    pending('pending-1');
    index.replaced('pending-1', 'pty-exec');
    expect(index.byExecutionId('pty-exec')).toMatchObject({ pty: true, startedAt: 100 });

    index.bound('pty-exec', 'process:1', undefined);
    expect(index.byWorkKey('pty:process:1')).toMatchObject({ executionId: 'pty-exec', startedAt: 100 });
    expect(index.all()).toHaveLength(1);

    index.finishedByWorkKey('pty:process:1', { exit: 0, reason: 'pty-exit' });
    expect(ended).toHaveLength(1);
  });

  it('bound with no turn creates one from its origin; an existing pty key is left alone', () => {
    index.bound('blk', 'process:2', undefined, { processId: 'p1', desktopId: 'd1', command: 'htop', startedAt: 5 });
    index.bound('blk-2', 'process:2', undefined, { processId: 'p9', desktopId: 'd9', command: 'other' });
    expect(index.all()).toHaveLength(1);
    expect(index.byWorkKey('pty:process:2')).toMatchObject({ processId: 'p1', startedAt: 5 });
  });

  it('backgrounded is not an ending; the later completion is', () => {
    pending('pending-1');
    index.started('pending-1', 'x-1', 200);
    index.backgrounded('x-1');
    expect(index.byWorkKey('cmd:p1:x-1')?.backgrounded).toBe(true);
    expect(ended).toEqual([]);
    index.finished('x-1', { exit: 1, reason: 'complete' });
    expect(ended).toHaveLength(1);
  });

  it('adopt moves the turn to a tile; retiring the old block then leaves it', () => {
    index.bound('blk', 'process:3', undefined, { processId: 'shell', desktopId: 'd1', command: 'htop', startedAt: 7 });
    index.adopt('pty:process:3', { processId: 'tile' });
    index.retireExecution('blk');
    expect(index.byWorkKey('pty:process:3')).toMatchObject({ processId: 'tile', startedAt: 7 });
    expect(index.byWorkKey('pty:process:3')?.executionId).toBeUndefined();
    expect(ended).toEqual([]);
  });

  it('retiring a block or a process forgets its turns without ending them', () => {
    pending('a', 'p1');
    pending('b', 'p2');
    index.retireExecution('a');
    index.retireProcess('p2');
    expect(index.all()).toEqual([]);
    expect(ended).toEqual([]);
  });

  it('a stop produces no return; a lost or failed start does', () => {
    pending('a');
    index.finished('a', { reason: 'stopped' });
    pending('b');
    index.finished('b', { reason: 'lost' });
    pending('c');
    index.finished('c', { exit: -1, reason: 'failed-start' });
    expect(ended.map((e) => e.producesReturn)).toEqual([false, true, true]);
  });

  it('lastOutcome holds the last failure until the next turn starts there', () => {
    pending('a');
    index.started('a', 'x-a', 1);
    index.finished('x-a', { exit: 0, reason: 'complete', outcome: { outcome: 'passed', alerts: false } });
    expect(index.lastOutcome('p1')).toBeUndefined();

    pending('b');
    index.started('b', 'x-b', 2);
    index.finished('x-b', { exit: 127, reason: 'complete', outcome: { outcome: 'infra-failed', cause: 'tool-missing', alerts: true } });
    expect(index.lastOutcome('p1')).toEqual({ exit: 127, reason: 'complete' });

    pending('c');
    expect(index.lastOutcome('p1')).toEqual({ exit: 127, reason: 'complete' });
    index.started('c', 'x-c', 3);
    expect(index.lastOutcome('p1')).toBeUndefined();
  });

  it('failing tests are a delivered verdict, not a failure: nothing is held for them', () => {
    pending('a');
    index.started('a', 'x-a', 1);
    index.finished('x-a', { exit: 1, reason: 'complete', outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false } });
    expect(index.lastOutcome('p1')).toBeUndefined();
    // No outcome from the daemon (an older one): never a failure the daemon did not name.
    pending('b');
    index.started('b', 'x-b', 2);
    index.finished('x-b', { exit: 3, reason: 'complete' });
    expect(index.lastOutcome('p1')).toBeUndefined();
  });

  it('hydrate inserts what it lacks and emits nothing', () => {
    const turn = { workKey: 'cmd:p1:x-1', executionId: 'x-1', processId: 'p1', desktopId: 'd1', command: 'ls', startedAt: 1, pty: false };
    index.hydrate([turn, turn]);
    expect(index.all()).toHaveLength(1);
    expect(ended).toEqual([]);
  });

  it('register wires both retire hooks', () => {
    const hooks: { exec?: (id: string) => void; proc?: (id: string) => void } = {};
    index.register({
      onRetireExecution: (h) => { hooks.exec = h; return () => {}; },
      onRetireProcess: (h) => { hooks.proc = h; return () => {}; }
    });
    pending('a', 'p1');
    pending('b', 'p2');
    hooks.exec!('a');
    hooks.proc!('p2');
    expect(index.all()).toEqual([]);
  });
});
