import { describe, expect, it } from 'vitest';
import { endsWithNewBlock, startTimes } from './pane-follow';

const at = (...ms: number[]) => ms.map((t) => ({ startTime: new Date(t) }));

describe('endsWithNewBlock', () => {
  it('is true for a command run, at the history cap too (the oldest block goes, the count stays)', () => {
    expect(endsWithNewBlock(startTimes(at(1, 2, 3)), at(1, 2, 3, 4))).toBe(true);
    expect(endsWithNewBlock(startTimes(at(1, 2, 3)), at(2, 3, 4))).toBe(true);
  });

  it('is true for the first command and for one after a clear', () => {
    expect(endsWithNewBlock(undefined, at(1))).toBe(true);
    expect(endsWithNewBlock(startTimes([]), at(5))).toBe(true);
  });

  it('is false when nothing was added: the same list, an eviction, or the last block removed', () => {
    const before = startTimes(at(1, 2, 3));
    expect(endsWithNewBlock(before, at(1, 2, 3))).toBe(false);
    expect(endsWithNewBlock(before, at(2, 3))).toBe(false);
    expect(endsWithNewBlock(before, at(1, 2))).toBe(false);
    expect(endsWithNewBlock(before, [])).toBe(false);
  });
});
