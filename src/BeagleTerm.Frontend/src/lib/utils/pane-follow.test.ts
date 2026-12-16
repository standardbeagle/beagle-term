import { describe, expect, it } from 'vitest';
import { endsWithNewBlock, submitTimes } from './pane-follow';

const at = (...ms: number[]) => ms.map((t) => ({ startTime: new Date(t) }));

describe('endsWithNewBlock', () => {
  it('is true for a command run, at the history cap too (the oldest block goes, the count stays)', () => {
    expect(endsWithNewBlock(submitTimes(at(1, 2, 3)), at(1, 2, 3, 4))).toBe(true);
    expect(endsWithNewBlock(submitTimes(at(1, 2, 3)), at(2, 3, 4))).toBe(true);
  });

  it('is true for the first command and for one after a clear', () => {
    expect(endsWithNewBlock(undefined, at(1))).toBe(true);
    expect(endsWithNewBlock(submitTimes([]), at(5))).toBe(true);
  });

  it('is true when a command is queued, and false when that one starts (renamed, its clock restarted)', () => {
    const running = { startTime: new Date(1) };
    const queued = { startTime: new Date(2) };
    expect(endsWithNewBlock(submitTimes([running]), [running, queued])).toBe(true);
    const started = { startTime: new Date(900), submittedAt: queued.startTime };
    expect(endsWithNewBlock(submitTimes([running, queued]), [running, started])).toBe(false);
  });

  it('is false when nothing was added: the same list, an eviction, or the last block removed', () => {
    const before = submitTimes(at(1, 2, 3));
    expect(endsWithNewBlock(before, at(1, 2, 3))).toBe(false);
    expect(endsWithNewBlock(before, at(2, 3))).toBe(false);
    expect(endsWithNewBlock(before, at(1, 2))).toBe(false);
    expect(endsWithNewBlock(before, [])).toBe(false);
  });
});
