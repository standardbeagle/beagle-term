import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cursorBlinkRest } from './cursor-blink-rest';

describe('cursorBlinkRest', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('blinks while typing and rests after the last key', () => {
    const options = { cursorBlink: true, cursorStyle: 'block' };
    const blink = cursorBlinkRest(options, 1000);
    blink.wake();
    vi.advanceTimersByTime(900);
    blink.wake();
    vi.advanceTimersByTime(900);
    expect(options.cursorBlink).toBe(true);
    vi.advanceTimersByTime(200);
    expect(options.cursorBlink).toBe(false);
    expect(vi.getTimerCount()).toBe(0);
    blink.wake();
    expect(options.cursorBlink).toBe(true);
    blink.dispose();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('never turns blinking on for a read-only terminal', () => {
    const options = { cursorBlink: false, cursorStyle: 'underline' };
    cursorBlinkRest(options, 1000).wake();
    expect(options.cursorBlink).toBe(false);
    expect(vi.getTimerCount()).toBe(0);
  });
});
