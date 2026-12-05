import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { createActivityClock } from './activity-clock.svelte';

/**
 * The shared clock behind every activity ring. It must run only while somebody holds it — one
 * interval for all holders, started by the first and stopped by the last (cleanup-on-destroy).
 */
describe('activity clock', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  it('does not tick until acquired', () => {
    const clock = createActivityClock(1000);
    const start = clock.now;
    vi.advanceTimersByTime(5000);
    expect(clock.now).toBe(start);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('jumps to the present on acquire, then advances every interval', () => {
    const clock = createActivityClock(1000);
    vi.advanceTimersByTime(60_000);
    const release = clock.acquire();
    expect(clock.now).toBe(Date.now());

    const t = clock.now;
    vi.advanceTimersByTime(3000);
    expect(clock.now).toBe(t + 3000);
    release();
  });

  it('shares one interval between holders and stops with the last release', () => {
    const clock = createActivityClock(1000);
    const r1 = clock.acquire();
    const r2 = clock.acquire();
    expect(clock.holders).toBe(2);
    expect(vi.getTimerCount()).toBe(1);

    r1();
    expect(clock.holders).toBe(1);
    expect(vi.getTimerCount()).toBe(1);

    r2();
    expect(clock.holders).toBe(0);
    expect(vi.getTimerCount()).toBe(0);

    const frozen = clock.now;
    vi.advanceTimersByTime(5000);
    expect(clock.now).toBe(frozen);
  });

  it('treats a repeated release as one release', () => {
    const clock = createActivityClock(1000);
    const r1 = clock.acquire();
    const r2 = clock.acquire();
    r1();
    r1();
    expect(clock.holders).toBe(1);
    expect(vi.getTimerCount()).toBe(1);
    r2();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('pauses while nobody can see the page and jumps to the present when they can', () => {
    let visible = true;
    const listeners = new Set<(v: boolean) => void>();
    const visibility = {
      isVisible: () => visible,
      subscribe(fn: (v: boolean) => void) { listeners.add(fn); return () => { listeners.delete(fn); }; }
    };
    const set = (v: boolean) => { visible = v; for (const fn of listeners) fn(v); };
    const clock = createActivityClock(1000, visibility);

    const release = clock.acquire();
    expect(vi.getTimerCount()).toBe(1);

    set(false); // minimized
    expect(vi.getTimerCount()).toBe(0);
    const frozen = clock.now;
    vi.advanceTimersByTime(60_000);
    expect(clock.now).toBe(frozen);
    expect(clock.holders).toBe(1); // holders stay; only the ticking stops

    set(true);
    expect(clock.now).toBe(Date.now());
    expect(vi.getTimerCount()).toBe(1);

    release();
    expect(vi.getTimerCount()).toBe(0);
    expect(listeners.size).toBe(0);
  });

  it('does not start while the page is hidden', () => {
    const clock = createActivityClock(1000, { isVisible: () => false, subscribe: () => () => {} });
    const release = clock.acquire();
    expect(vi.getTimerCount()).toBe(0);
    release();
  });

  it('a release and acquire in one turn (a holder re-running) does not write the clock', async () => {
    // The pulse's condition is derived from `now`: a write on its re-acquire invalidated it again,
    // and it looped until Svelte threw effect_update_depth_exceeded.
    const clock = createActivityClock(1000);
    const first = clock.acquire();
    const t = clock.now;
    vi.setSystemTime(Date.now() + 7);
    first();
    const again = clock.acquire();
    expect(clock.now).toBe(t);
    expect(vi.getTimerCount()).toBe(1);
    again();
    // A stop that outlives the turn is a real one: the next acquire jumps to the present.
    await Promise.resolve();
    vi.setSystemTime(Date.now() + 5000);
    const later = clock.acquire();
    expect(clock.now).toBe(Date.now());
    later();
  });

  it('restarts after it has stopped', () => {
    const clock = createActivityClock(1000);
    clock.acquire()();
    const release = clock.acquire();
    expect(vi.getTimerCount()).toBe(1);
    const t = clock.now;
    vi.advanceTimersByTime(1000);
    expect(clock.now).toBe(t + 1000);
    release();
  });
});
