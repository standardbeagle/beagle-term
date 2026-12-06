import { describe, it, expect } from 'vitest';
import { hiddenNeedingAttention, blockSessionId } from './hidden-attention';
import type { Execution } from '$lib/types';

function block(id: string, attachSessionId?: string, extra: Partial<Execution> = {}): Execution {
  return {
    id, command: 'x', sessionId: 'sm', startTime: new Date(),
    outputs: attachSessionId ? [{ type: 'pty', attachSessionId } as Execution['outputs'][number]] : [],
    ...extra
  } as Execution;
}

const none = () => undefined;

describe('hiddenNeedingAttention', () => {
  it('counts the blocks a full-screen terminal covers in its own pane that need the user', () => {
    const rendered = [
      { execution: block('failed', 'p-gone'), parked: false, processId: 'ps' },
      { execution: block('full', 'p-live'), parked: false, processId: 'ps' },
      { execution: block('fine', 'p-ok'), parked: false, processId: 'ps' }
    ];
    const needs = (sid: string) => sid === 'p-gone' || sid === 'p-live';
    // The full-screen block itself is on screen, so it is not counted.
    expect(hiddenNeedingAttention(rendered, 'full', needs, none)).toBe(1);
  });

  it('is 0 with nothing full screen, and ignores parked blocks and other processes', () => {
    const rendered = [
      { execution: block('a', 'p-1'), parked: true, processId: 'ps' },
      { execution: block('b', 'p-2'), parked: false, processId: 'other' },
      { execution: block('full', 'p-3'), parked: false, processId: 'ps' }
    ];
    const all = () => true;
    expect(hiddenNeedingAttention(rendered, null, all, none)).toBe(0);
    expect(hiddenNeedingAttention(rendered, 'full', all, none)).toBe(0);
  });

  it('counts a tombstone by the session it stands for', () => {
    const rendered = [
      { execution: block('lost', undefined, { lostSessionId: 'p-lost' }), parked: false, processId: 'ps' },
      { execution: block('full', 'p-live'), parked: false, processId: 'ps' }
    ];
    expect(hiddenNeedingAttention(rendered, 'full', (sid) => sid === 'p-lost', none)).toBe(1);
  });
});

describe('blockSessionId', () => {
  it("prefers the block's live spawn over the process it was restored to attach", () => {
    expect(blockSessionId(block('e', 'p-attach'), () => 'p-live')).toBe('p-live');
    expect(blockSessionId(block('e', 'p-attach'), none)).toBe('p-attach');
    expect(blockSessionId(block('e'), none)).toBeUndefined();
  });
});
