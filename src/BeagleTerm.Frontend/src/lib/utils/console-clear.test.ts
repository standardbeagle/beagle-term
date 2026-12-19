import { describe, it, expect } from 'vitest';
import type { Execution } from '$lib/types';
import { clearedCount, foldForClear, keepsThroughClear, unfoldCleared } from './console-clear';

/**
 * The clear rule: `clear`, `cls`, `Clear-Host` and Ctrl+L clear the VIEW, as a shell does. Ended
 * blocks fold away (and can come back); work still going stays — a running or queued command, and
 * a block whose inline terminal is live. Nothing is removed.
 */
function block(id: string, opts: { ended?: boolean; cleared?: boolean } = {}): Execution {
  return {
    id,
    command: id,
    sessionId: 's',
    startTime: new Date(0),
    outputs: [],
    ...(opts.ended ? { endTime: new Date(1) } : {}),
    ...(opts.cleared ? { clearedFromView: true } : {})
  };
}

describe('keepsThroughClear', () => {
  it('keeps a running or queued command', () => {
    expect(keepsThroughClear(block('run'), { holdsLiveInlinePty: false })).toBe(true);
  });

  it('keeps an ended block that still holds a live inline terminal', () => {
    expect(keepsThroughClear(block('pty', { ended: true }), { holdsLiveInlinePty: true })).toBe(true);
  });

  it('folds an ended block with nothing live', () => {
    expect(keepsThroughClear(block('done', { ended: true }), { holdsLiveInlinePty: false })).toBe(false);
  });

  it('folds the clear block itself even though it has not finished', () => {
    expect(keepsThroughClear(block('cls'), { holdsLiveInlinePty: false, clearBlockId: 'cls' })).toBe(false);
  });
});

describe('foldForClear / unfoldCleared', () => {
  it('folds only what the rule takes, removes nothing, and counts what it folded', () => {
    const list = [block('a', { ended: true }), block('top'), block('b', { ended: true }), block('claude', { ended: true })];
    const live = new Set(['claude']);

    expect(foldForClear(list, (id) => live.has(id))).toBe(2);
    expect(list.map((e) => e.id)).toEqual(['a', 'top', 'b', 'claude']);
    expect(list.filter((e) => !e.clearedFromView).map((e) => e.id)).toEqual(['top', 'claude']);
    expect(clearedCount(list)).toBe(2);
  });

  it('a block kept by one clear is folded by the next once it has ended', () => {
    const list = [block('a', { ended: true, cleared: true }), block('top')];
    expect(foldForClear(list, () => false)).toBe(0);
    list[1].endTime = new Date(2);
    expect(foldForClear(list, () => false)).toBe(1);
    expect(clearedCount(list)).toBe(2);
  });

  it('unfold brings every folded block back', () => {
    const list = [block('a', { ended: true, cleared: true }), block('b', { ended: true, cleared: true }), block('c')];
    expect(unfoldCleared(list)).toBe(2);
    expect(clearedCount(list)).toBe(0);
    expect(list.every((e) => !('clearedFromView' in e))).toBe(true);
  });
});
