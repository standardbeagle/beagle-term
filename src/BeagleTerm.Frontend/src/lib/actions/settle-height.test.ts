import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { createHeightSettler } from './settle-height';

type Call = [number | null, boolean];

describe('createHeightSettler', () => {
  let calls: Call[];
  let reduce = false;
  const make = () => createHeightSettler((h, a) => calls.push([h, a]), { delay: 120, reduceMotion: () => reduce });

  beforeEach(() => { calls = []; reduce = false; vi.useFakeTimers(); });
  afterEach(() => vi.useRealTimers());

  it('takes the first measurement as is: a card paints at its own height', () => {
    const s = make();
    s.measure(26, 200);
    expect(calls).toEqual([]);
  });

  it('holds, then makes ONE move for several changes inside the window', () => {
    const s = make();
    s.measure(26, 200);
    s.measure(40, 200);          // the place line
    expect(calls).toEqual([[26, false]]);   // held where it was: nothing below moves yet
    vi.advanceTimersByTime(60);
    s.measure(58, 200);          // a holder line, 60ms later
    expect(calls).toHaveLength(1);
    vi.advanceTimersByTime(60);
    expect(calls).toEqual([[26, false], [58, true]]);
    s.settled();
    expect(calls.at(-1)).toEqual([null, false]);
  });

  it('makes no move for a change undone inside the window', () => {
    const s = make();
    s.measure(40, 200);
    s.measure(58, 200);
    s.measure(40, 200);
    vi.advanceTimersByTime(120);
    expect(calls).toEqual([[40, false], [null, false]]);
  });

  it('retargets a move already running instead of starting another', () => {
    const s = make();
    s.measure(26, 200);
    s.measure(40, 200);
    vi.advanceTimersByTime(120);
    s.measure(58, 200);
    expect(calls).toEqual([[26, false], [40, true], [58, true]]);
  });

  it('follows a width change at once (the rail was resized)', () => {
    const s = make();
    s.measure(40, 200);
    s.measure(58, 120);
    expect(calls).toEqual([]);
  });

  it('follows every change at once under reduced motion', () => {
    const s = make();
    s.measure(26, 200);
    reduce = true;
    s.measure(40, 200);
    vi.advanceTimersByTime(500);
    expect(calls).toEqual([]);
  });
});
