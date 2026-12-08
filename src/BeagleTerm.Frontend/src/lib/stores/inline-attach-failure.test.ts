import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * An inline terminal's attach that failed WITHOUT proving the process gone (a "Process … not
 * found" from a daemon that is not the named host's, a busy host, a dropped bridge) is an
 * `unverified` interruption — never a raw "Could not attach" line on a block that then stays open
 * with no way to retry or dismiss it.
 */

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, (p: unknown) => void>() }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast: vi.fn() } }));
vi.mock('$lib/stores/messages', () => ({
  on: vi.fn((type: string, fn: (p: unknown) => void) => { handlers.set(type, fn); return () => handlers.delete(type); })
}));

import { createInlineAttachFailure } from './inline-attach-failure';
import { interruptions } from './interruptions.svelte';

function setup() {
  const deps = {
    ownerOf: vi.fn(() => 'proc-ps'),
    sessionManagerOf: vi.fn(() => 'sm-wsl'),
    reattach: vi.fn(),
    endBlock: vi.fn(),
    forgetRecord: vi.fn()
  };
  const failure = createInlineAttachFailure(deps);
  failure.subscribe();
  return { deps, failure };
}

beforeEach(() => {
  interruptions.reset();
  handlers.clear();
});

describe('inline attach failure', () => {
  it('is retried quietly first, then surfaces as an unverified marker the owner process carries', () => {
    const { failure } = setup();
    expect(failure.report('exec-1', 'p-1', "Process 'p-1' not found")).toBe(true);
    expect(interruptions.isRecovering('p-1')).toBe(true);
    expect(interruptions.reasonFor('p-1')).toBeUndefined();

    interruptions.endQuietRecovery();
    expect(interruptions.reasonFor('p-1')).toBe('unverified');
    const entry = interruptions.entryFor('p-1');
    expect(entry?.ownerProcessId).toBe('proc-ps');
    expect(entry?.sessionManagerId).toBe('sm-wsl');
    expect(entry?.detail).toBe("Process 'p-1' not found");
    expect(entry?.retry).toBeTypeOf('function');
  });

  it('Retry re-attaches the process; Dismiss ends the block and retires its record', () => {
    const { deps, failure } = setup();
    failure.report('exec-1', 'p-1', 'boom');
    interruptions.endQuietRecovery();

    interruptions.entryFor('p-1')!.retry!();
    expect(deps.reattach).toHaveBeenCalledWith('p-1');
    expect(deps.forgetRecord).not.toHaveBeenCalled();

    interruptions.dismissSession('p-1');
    expect(deps.endBlock).toHaveBeenCalledWith('exec-1');
    expect(deps.forgetRecord).toHaveBeenCalledWith('p-1');
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
  });

  it('an attach answered for the process is the evidence that clears it', () => {
    const { deps, failure } = setup();
    failure.report('exec-1', 'p-1', 'boom');
    handlers.get('process:attached')!({ processId: 'p-1' });
    expect(interruptions.isRecovering('p-1')).toBe(false);
    interruptions.endQuietRecovery();
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
    expect(deps.forgetRecord).not.toHaveBeenCalled();
  });

  it('a quiet retry that fails again does not stack a second report', () => {
    const { failure } = setup();
    failure.report('exec-1', 'p-1', 'boom');
    failure.report('exec-1', 'p-1', 'boom again');
    interruptions.endQuietRecovery();
    expect(interruptions.interruptions.filter((i) => i.sessionIds.includes('p-1'))).toHaveLength(1);
  });
});
