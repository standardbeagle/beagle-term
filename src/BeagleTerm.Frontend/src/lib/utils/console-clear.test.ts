import { describe, it, expect } from 'vitest';
import type { Execution } from '$lib/types';
import { keepsThroughClear, MAX_CLEARED_COMMANDS, withClearedCommands } from './console-clear';

/**
 * The clear rule: finished output goes; work still going stays — a running or queued command, and a block whose inline
 * terminal is live.
 */
function block(id: string, ended = false): Execution {
  return { id, command: id, sessionId: 's', startTime: new Date(0), outputs: [], ...(ended ? { endTime: new Date(1) } : {}) };
}

describe('keepsThroughClear', () => {
  it('keeps a running or queued command', () => {
    expect(keepsThroughClear(block('run'), { holdsLiveInlinePty: false })).toBe(true);
  });

  it('keeps an ended block that still holds a live inline terminal', () => {
    expect(keepsThroughClear(block('pty', true), { holdsLiveInlinePty: true })).toBe(true);
  });

  it('takes an ended block with nothing live', () => {
    expect(keepsThroughClear(block('done', true), { holdsLiveInlinePty: false })).toBe(false);
  });

  it('takes a command a restart cut off: it has no end and runs nothing', () => {
    expect(keepsThroughClear({ ...block('cut'), cancelled: true }, { holdsLiveInlinePty: false })).toBe(false);
  });

  it('takes the clear block itself even though it has not finished', () => {
    expect(keepsThroughClear(block('cls'), { holdsLiveInlinePty: false, clearBlockId: 'cls' })).toBe(false);
  });
});

describe('withClearedCommands', () => {
  it('keeps what was typed, per machine, without repeats of the one before', () => {
    expect(withClearedCommands([{ command: 'ls' }], [{ command: 'ls' }, { command: 'ls', hostKey: 'b' }, { command: '  ' }, { command: 'make' }]))
      .toEqual([{ command: 'ls' }, { command: 'ls', hostKey: 'b' }, { command: 'make' }]);
  });

  it('is bounded: the oldest go', () => {
    const many = Array.from({ length: MAX_CLEARED_COMMANDS + 5 }, (_, i) => ({ command: `c${i}` }));
    const kept = withClearedCommands([], many);
    expect(kept).toHaveLength(MAX_CLEARED_COMMANDS);
    expect(kept[0].command).toBe('c5');
  });
});
