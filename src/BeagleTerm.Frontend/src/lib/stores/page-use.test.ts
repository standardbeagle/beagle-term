import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPageUse, UNUSED_AFTER_MS, UNUSED_POLL_MS, whileInUse } from './page-use';

function flag(initial: boolean) {
  let value = initial;
  const listeners = new Set<(v: boolean) => void>();
  return {
    isVisible: () => value,
    inUse: () => value,
    subscribe(l: (v: boolean) => void) { listeners.add(l); return () => { listeners.delete(l); }; },
    set(v: boolean) { value = v; for (const l of [...listeners]) l(v); },
  };
}

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('page use', () => {
  it('ends five minutes after the last touch, and the next touch starts it again', () => {
    const target = new EventTarget();
    const use = createPageUse(target);
    const seen: boolean[] = [];
    use.subscribe((v) => seen.push(v));
    const stop = use.start();

    vi.advanceTimersByTime(UNUSED_AFTER_MS - 1000);
    target.dispatchEvent(new Event('pointermove'));
    vi.advanceTimersByTime(UNUSED_AFTER_MS - 1000);
    expect(use.inUse()).toBe(true);
    vi.advanceTimersByTime(1000);
    expect(use.inUse()).toBe(false);

    target.dispatchEvent(new Event('keydown'));
    expect(use.inUse()).toBe(true);
    expect(seen).toEqual([false, true]);
    vi.advanceTimersByTime(UNUSED_AFTER_MS);
    expect(use.inUse()).toBe(false);
    stop();
  });

  it('starts again when the window is brought up, and readers read once for it', () => {
    const page = flag(true);
    const use = createPageUse(new EventTarget(), page);
    const stop = use.start();
    const tick = vi.fn();
    const stopReading = whileInUse(tick, 10_000, { visibility: page, use });
    page.set(false);
    vi.advanceTimersByTime(UNUSED_AFTER_MS);
    expect(use.inUse()).toBe(false);
    expect(tick).not.toHaveBeenCalled();

    page.set(true);
    expect(use.inUse()).toBe(true);
    expect(tick).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(10_000);
    expect(tick).toHaveBeenCalledTimes(2);
    stopReading();
    stop();
  });

  it('holds one timer however much the pointer moves, none while unused, and stop leaves nothing', () => {
    const target = new EventTarget();
    const use = createPageUse(target);
    const stop = use.start();
    for (let i = 0; i < 100; i++) target.dispatchEvent(new Event('pointermove'));
    expect(vi.getTimerCount()).toBe(1);
    vi.advanceTimersByTime(UNUSED_AFTER_MS);
    expect(vi.getTimerCount()).toBe(0);
    target.dispatchEvent(new Event('wheel'));
    stop();
    expect(vi.getTimerCount()).toBe(0);
    target.dispatchEvent(new Event('wheel'));
    expect(vi.getTimerCount()).toBe(0);
  });
});

describe('whileInUse', () => {
  it('reads at its own pace in use, once a minute untouched, and at once on the first touch', () => {
    const visibility = flag(true), use = flag(true), tick = vi.fn();
    const stop = whileInUse(tick, 10_000, { visibility, use });
    vi.advanceTimersByTime(60_000);
    expect(tick).toHaveBeenCalledTimes(6);

    use.set(false);
    tick.mockClear();
    vi.advanceTimersByTime(3 * UNUSED_POLL_MS);
    expect(tick).toHaveBeenCalledTimes(3);

    tick.mockClear();
    use.set(true);
    expect(tick).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(10_000);
    expect(tick).toHaveBeenCalledTimes(2);
    stop();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('reads nothing while it cannot be seen, whatever is touched, and once on being seen', () => {
    const visibility = flag(false), use = flag(false), tick = vi.fn();
    const stop = whileInUse(tick, 10_000, { visibility, use });
    use.set(true);
    vi.advanceTimersByTime(120_000);
    expect(tick).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);
    visibility.set(true);
    expect(tick).toHaveBeenCalledTimes(1);
    stop();
  });

  it('never reads an untouched window faster than one in use', () => {
    const use = flag(false), tick = vi.fn();
    const stop = whileInUse(tick, 90_000, { visibility: flag(true), use });
    vi.advanceTimersByTime(89_000);
    expect(tick).not.toHaveBeenCalled();
    stop();
  });
});
