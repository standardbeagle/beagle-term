import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * A daemon restart reported by the backend's reconcile (`process:interrupted`) is a casualty, not
 * an exit: the block ends in place, the layout record is KEPT, and the loss lands in
 * `interruptions` with Dismiss (retire) and Restart. It used to arrive as a clean `process:exited`,
 * which forgot the record — a restart silently erased what the desktop held.
 */

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: vi.fn() }
}));
vi.mock('$lib/stores/messages', () => ({ on: vi.fn(() => () => {}) }));

import { createInlinePtyInterruption } from './inline-pty-interruption';
import { interruptions } from './interruptions.svelte';
import type { Execution } from '$lib/types';

function block(id: string, attachSessionId: string, command = '/x htop'): Execution {
  return {
    id, command, sessionId: 'sm-1', startTime: new Date(),
    outputs: [{ type: 'pty', attachSessionId } as Execution['outputs'][number]]
  } as Execution;
}

function setup(states: [string, { executions: Execution[] }][]) {
  const deps = {
    processStates: () => states,
    liveSession: vi.fn(() => undefined),
    completePtyExecution: vi.fn(),
    dropFromReverify: vi.fn(),
    forgetRecord: vi.fn(),
    spawnInline: vi.fn()
  };
  return { deps, handler: createInlinePtyInterruption(deps) };
}

beforeEach(() => interruptions.reset());

describe('inline PTY daemon-restart interruption', () => {
  it('ends the block, keeps the record, and reports a daemon-restarted interruption for its owner', () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1')] }]]);

    expect(handler.handle({ sessionManagerId: 'sm-1', processIds: ['p-1'], reason: 'daemon-restarted' })).toBe(true);

    expect(deps.completePtyExecution).toHaveBeenCalledWith('e1', null);
    expect(deps.dropFromReverify).toHaveBeenCalledWith('p-1');
    // The record is the user's to retire, not ours.
    expect(deps.forgetRecord).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
    expect(interruptions.forOwner('proc-a')).toBe('daemon-restarted');

    const entry = interruptions.interruptions[0];
    entry.retire?.('p-1');
    expect(deps.forgetRecord).toHaveBeenCalledWith('p-1');
    entry.restart?.('p-1');
    // The session id rides along so the restart can look up the directory it was recorded in.
    expect(deps.spawnInline).toHaveBeenCalledWith('proc-a', '/x htop', 'sm-1', 'p-1');
  });

  it('ignores any other reason, and sessions restore already reported', () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1')] }]]);
    expect(handler.handle({ processIds: ['p-1'], reason: 'something-else' })).toBe(false);

    interruptions.report({ sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted' });
    expect(handler.handle({ processIds: ['p-1'], reason: 'daemon-restarted' })).toBe(false);
    expect(deps.completePtyExecution).not.toHaveBeenCalled();
  });

  it('touches no block bound to another session', () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-other')] }]]);
    expect(handler.handle({ processIds: ['p-1'], reason: 'daemon-restarted' })).toBe(false);
    expect(deps.completePtyExecution).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
  });
});
