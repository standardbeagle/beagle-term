import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * A daemon restart reported by the backend's reconcile (`process:interrupted`) is a casualty, not
 * an exit: the block ends in place, the layout record is KEPT, and the loss lands in
 * `interruptions` with Dismiss (retire) and Restart. It used to arrive as a clean `process:exited`,
 * which forgot the record — a restart silently erased what the desktop held.
 */

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { record: () => ({}), showToast: vi.fn() }
}));
vi.mock('$lib/stores/messages', () => ({ on: vi.fn(() => () => {}) }));

import { createInlinePtyInterruption } from './inline-pty-interruption';
import { interruptions } from './interruptions.svelte';
import type { Execution } from '$lib/types';
import type { RestartResult } from '$lib/utils/process-resume';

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
    spawnInline: vi.fn((): RestartResult | Promise<RestartResult> => ({ ok: true })),
    resumeInline: vi.fn((): RestartResult | Promise<RestartResult> => ({ ok: true })),
    removeBlock: vi.fn()
  };
  return { deps, handler: createInlinePtyInterruption(deps) };
}

beforeEach(() => interruptions.reset());

describe('inline PTY daemon-restart interruption: OSC 7577 Resume', () => {
  it("offers the daemon's resume command per session, runs it as given, and replaces the lost block", () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1'), block('e2', 'p-2')] }]]);
    handler.handle({
      sessionManagerId: 'sm-1', processIds: ['p-1', 'p-2'], reason: 'daemon-restarted',
      resumable: { 'p-1': { argv: ['nvim', '-S', '/work/s.vim'], cwd: '/src' } }
    });
    const entry = interruptions.interruptions[0];
    expect(entry.resumeCommand?.('p-1')).toEqual({ argv: ['nvim', '-S', '/work/s.vim'], cwd: '/src' });
    expect(entry.resumeCommand?.('p-2')).toBeUndefined();

    expect(entry.resume?.('p-1')).toMatchObject({ ok: true });
    expect(deps.resumeInline).toHaveBeenCalledWith('proc-a', { argv: ['nvim', '-S', '/work/s.vim'], cwd: '/src' }, 'sm-1', 'p-1');
    expect(deps.spawnInline).not.toHaveBeenCalled();
    expect(deps.removeBlock).toHaveBeenCalledWith('proc-a', 'e1');
    expect(deps.removeBlock).not.toHaveBeenCalledWith('proc-a', 'e2');
  });

  it('a session with no recorded command is not resumed', () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1')] }]]);
    handler.handle({ sessionManagerId: 'sm-1', processIds: ['p-1'], reason: 'daemon-restarted' });
    const entry = interruptions.interruptions[0];
    expect(entry.resumeCommand?.('p-1')).toBeUndefined();
    expect(entry.resume?.('p-1')).toMatchObject({ ok: false });
    expect(deps.resumeInline).not.toHaveBeenCalled();
  });
});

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
    expect(deps.spawnInline).toHaveBeenCalledWith('proc-a', '/x htop', 'sm-1', 'p-1', undefined, undefined);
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

  it('a restart that started replaces the lost block instead of appending beside it', async () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1'), block('e2', 'p-2')] }]]);
    handler.handle({ sessionManagerId: 'sm-1', processIds: ['p-1', 'p-2'], reason: 'daemon-restarted' });
    const entry = interruptions.interruptions[0];

    expect(entry.restart?.('p-1')).toMatchObject({ ok: true });
    expect(deps.removeBlock).toHaveBeenCalledWith('proc-a', 'e1');
    // Only the restarted session's block: the other loss is still waiting on its own marker.
    expect(deps.removeBlock).not.toHaveBeenCalledWith('proc-a', 'e2');

    // An asynchronous restart (the host resolves the line first) replaces once it says it started.
    deps.spawnInline.mockReturnValueOnce(Promise.resolve({ ok: true }));
    await entry.restart?.('p-2');
    expect(deps.removeBlock).toHaveBeenCalledWith('proc-a', 'e2');
  });

  it('a refused restart leaves the lost block where it is', async () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1')] }]]);
    handler.handle({ sessionManagerId: 'sm-1', processIds: ['p-1'], reason: 'daemon-restarted' });
    const entry = interruptions.interruptions[0];

    deps.spawnInline.mockReturnValueOnce({ ok: false, message: 'no directory' });
    expect(entry.restart?.('p-1')).toEqual({ ok: false, message: 'no directory' });
    deps.spawnInline.mockReturnValueOnce(Promise.resolve({ ok: false, message: 'owner gone' }));
    await entry.restart?.('p-1');
    expect(deps.removeBlock).not.toHaveBeenCalled();
  });
});

describe('inline PTY daemon-restart interruption: a replaced daemon (sm:retired)', () => {
  it('carries the host, so the loss joins its restart notice and a replace the user asked for restarts it', () => {
    const { deps, handler } = setup([['proc-a', { executions: [block('e1', 'p-1', 'claude --continue')] }]]);
    const report = vi.spyOn(interruptions, 'report');

    // sm:retired names no live manager: the restart goes to the owner's current one.
    const changed = handler.handle({ processIds: ['p-1'], reason: 'daemon-restarted', connectionKey: 'beagle@hub:22' });

    expect(changed).toBe(true);
    expect(deps.completePtyExecution).toHaveBeenCalledWith('e1', null);
    expect(deps.forgetRecord).not.toHaveBeenCalled();
    expect(report).toHaveBeenCalledWith(expect.objectContaining({
      reason: 'daemon-restarted', connectionKey: 'beagle@hub:22', sessionIds: ['p-1']
    }));
    report.mockRestore();
  });
});

describe("inline PTY daemon-restart interruption: the daemon's continuable answer", () => {
  const answer = (back?: string, more: object = {}) => ({ restart: true, continue: false, why: 'x', ...(back ? { back } : {}), ...more });

  it('reads how each session comes back, and names the lost id on the restart', () => {
    const ids = ['p-shell', 'p-chat', 'p-asked', 'p-none', 'p-old', 'p-odd'];
    const { deps, handler } = setup([['proc-a', { executions: ids.map((id, i) => block(`e${i}`, id)) }]]);
    handler.handle({
      sessionManagerId: 'sm-1', processIds: ids, reason: 'daemon-restarted',
      continuable: {
        'p-shell': answer('shell'), 'p-chat': answer('conversation'), 'p-asked': answer('asked'),
        'p-none': answer('none', { restart: false, why: 'not-run-again' }),
        // An older server says restart and not what it means; a newer one may use a word this page doesn't know.
        'p-old': answer(), 'p-odd': answer('somehow')
      }
    });
    const entry = interruptions.interruptions[0];
    expect(ids.map((id) => entry.autoRestart?.(id))).toEqual(['restart', 'conversation', 'restart', null, null, null]);
    expect(entry.autoRestart?.('p-unknown')).toBeNull();

    void entry.restart?.('p-shell');
    expect(deps.spawnInline).toHaveBeenCalledWith('proc-a', '/x htop', 'sm-1', 'p-shell', undefined, undefined);
    void entry.restart?.('p-asked', undefined, true);
    expect(deps.spawnInline).toHaveBeenLastCalledWith('proc-a', '/x htop', 'sm-1', 'p-asked', undefined, true);
  });

  it('says whether a press would run a command again', () => {
    const { handler } = setup([['proc-a', { executions: [
      block('e1', 'p-cmd', '/x npm run build'), block('e2', 'p-shell', '/x pwsh -NoLogo'), block('e3', 'p-chat', 'claude')] }]]);
    handler.handle({ sessionManagerId: 'sm-1', processIds: ['p-cmd', 'p-shell', 'p-chat'], reason: 'daemon-restarted' });
    const entry = interruptions.interruptions[0];
    expect(['p-cmd', 'p-shell', 'p-chat'].map((id) => entry.runsAgain?.(id))).toEqual([true, false, false]);
  });
});
