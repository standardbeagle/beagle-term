import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPacer } from './paced-value';

describe('createPacer', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('applies the first value at once, then the newest at most once per interval', () => {
    const seen: number[] = [];
    const p = createPacer<number>((v) => seen.push(v));
    p.configure({ intervalMs: 100, visible: true });
    p.push(1);
    expect(seen).toEqual([1]);
    for (let i = 2; i <= 10; i++) { vi.advanceTimersByTime(10); p.push(i); }
    expect(seen).toEqual([1]);
    vi.advanceTimersByTime(10);
    expect(seen).toEqual([1, 10]);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('never holds back an urgent change, and 0 means live', () => {
    const seen: number[] = [];
    const p = createPacer<number>((v) => seen.push(v));
    p.configure({ intervalMs: 500, visible: true });
    p.push(1);
    p.push(2, true);
    expect(seen).toEqual([1, 2]);
    p.configure({ intervalMs: 0, visible: true });
    p.push(3);
    p.push(4);
    expect(seen).toEqual([1, 2, 3, 4]);
  });

  it('applies nothing while hidden, holds no timer, and catches up in one paint when shown', () => {
    const seen: number[] = [];
    const p = createPacer<number>((v) => seen.push(v));
    p.configure({ intervalMs: 100, visible: false });
    for (let i = 1; i <= 50; i++) { p.push(i, i % 7 === 0); vi.advanceTimersByTime(20); }
    expect(seen).toEqual([]);
    expect(vi.getTimerCount()).toBe(0);
    p.configure({ intervalMs: 100, visible: true });
    expect(seen).toEqual([50]);
    p.dispose();
  });
});
