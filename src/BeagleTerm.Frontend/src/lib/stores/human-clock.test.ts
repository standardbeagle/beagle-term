import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { createHumanClock, HUMAN_TICK_MS } from './human-clock.svelte';

/**
 * One clock for every "last activity" age: one timer for all holders, ticking on the wall clock's ten-second marks so
 * every counter turns together, and paused while nobody can see the page.
 */
function visibility() {
  let visible = true;
  const subs = new Set<(v: boolean) => void>();
  return {
    isVisible: () => visible,
    subscribe(fn: (v: boolean) => void) { subs.add(fn); return () => { subs.delete(fn); }; },
    set(v: boolean) { visible = v; for (const s of subs) s(v); }
  };
}

describe('human clock', () => {
  beforeEach(() => { vi.useFakeTimers(); vi.setSystemTime(Date.parse('2026-12-19T10:00:03Z')); });
  afterEach(() => { vi.useRealTimers(); });

  it('runs no timer until held', () => {
    createHumanClock({ visibility: visibility() });
    vi.advanceTimersByTime(60_000);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('ticks on the ten-second marks, not ten seconds after it was acquired', () => {
    const clock = createHumanClock({ visibility: visibility() });
    const release = clock.acquire();
    const start = clock.now;
    vi.advanceTimersByTime(6_999);
    expect(clock.now).toBe(start);
    vi.advanceTimersByTime(1);
    expect(clock.now % HUMAN_TICK_MS).toBe(0);
    const mark = clock.now;
    vi.advanceTimersByTime(HUMAN_TICK_MS);
    expect(clock.now).toBe(mark + HUMAN_TICK_MS);
    release();
  });

  it('shares one timer between every holder and stops with the last', () => {
    const clock = createHumanClock({ visibility: visibility() });
    const releases = Array.from({ length: 20 }, () => clock.acquire());
    expect(clock.holders).toBe(20);
    expect(vi.getTimerCount()).toBe(1);
    for (const r of releases) r();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('pauses while the page is hidden, and is current again when it is shown', () => {
    const vis = visibility();
    const clock = createHumanClock({ visibility: vis });
    const release = clock.acquire();
    vis.set(false);
    expect(vi.getTimerCount()).toBe(0);
    vi.advanceTimersByTime(120_000);
    vis.set(true);
    expect(clock.now).toBe(Date.now());
    expect(vi.getTimerCount()).toBe(1);
    release();
  });
});
