import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { createHoverIntent } from './hover-intent';

describe('hover intent', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  function make() {
    const changes: boolean[] = [];
    const h = createHoverIntent({ showDelay: 400, hideDelay: 150, onChange: (o) => changes.push(o) });
    return { h, changes };
  }

  it('opens only after the pointer rests, and not for a pass-over', () => {
    const { h, changes } = make();
    h.enter('anchor');
    vi.advanceTimersByTime(200);
    h.leave('anchor');
    vi.advanceTimersByTime(1000);
    expect(changes).toEqual([]);
    h.enter('anchor');
    vi.advanceTimersByTime(400);
    expect(changes).toEqual([true]);
    expect(h.open).toBe(true);
  });

  it('stays open while the pointer crosses from the card to its details', () => {
    const { h, changes } = make();
    h.enter('anchor');
    vi.advanceTimersByTime(400);
    h.leave('anchor');
    vi.advanceTimersByTime(100);
    h.enter('card');
    vi.advanceTimersByTime(1000);
    expect(changes).toEqual([true]);
    h.leave('card');
    vi.advanceTimersByTime(150);
    expect(changes).toEqual([true, false]);
  });

  it('opens on keyboard focus and closes when focus leaves', () => {
    const { h, changes } = make();
    h.enter('focus');
    vi.advanceTimersByTime(400);
    h.leave('focus');
    vi.advanceTimersByTime(150);
    expect(changes).toEqual([true, false]);
  });

  it('cancel closes at once and forgets what was engaged', () => {
    const { h, changes } = make();
    h.enter('anchor');
    h.enter('focus');
    vi.advanceTimersByTime(400);
    h.cancel();
    expect(changes).toEqual([true, false]);
    // A pending show is dropped too.
    h.enter('anchor');
    h.cancel();
    vi.advanceTimersByTime(1000);
    expect(changes).toEqual([true, false]);
  });

  it('entering the details alone never opens them', () => {
    const { h, changes } = make();
    h.enter('card');
    vi.advanceTimersByTime(1000);
    expect(changes).toEqual([]);
  });
});
