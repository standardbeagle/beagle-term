// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, it, expect, vi } from 'vitest';
import { inputMode, modeFor, startInputMode } from './input-mode.svelte';

describe('input mode follows the last input, not the hardware', () => {
  it('a touch switches to touch; a mouse or pen switches back; anything else keeps it', () => {
    expect(modeFor('touch', 'pointer')).toBe('touch');
    expect(modeFor('mouse', 'touch')).toBe('pointer');
    expect(modeFor('pen', 'touch')).toBe('pointer');
    expect(modeFor('', 'touch')).toBe('touch');
  });
});

describe('the mode changes once the press is over, its click included', () => {
  let stop: () => void;
  beforeEach(() => { vi.useFakeTimers(); inputMode.note('mouse'); stop = startInputMode(); });
  afterEach(() => { stop(); vi.useRealTimers(); });
  const heard = (type: string, pointerType: string) =>
    window.dispatchEvent(Object.assign(new Event(type), { pointerType }));

  it("a tap's click finds the layout it was aimed at, however late it comes", () => {
    heard('pointerup', 'touch');
    vi.advanceTimersByTime(50);
    expect(inputMode.current).toBe('pointer');
    heard('click', 'touch');
    expect(inputMode.current).toBe('pointer');
    vi.advanceTimersByTime(0);
    expect(inputMode.current).toBe('touch');
  });

  it('a touch without a click (a long press, a swipe) changes it too', () => {
    heard('pointerup', 'touch');
    vi.advanceTimersByTime(300);
    expect(inputMode.current).toBe('touch');
    heard('pointerup', 'mouse');
    vi.advanceTimersByTime(0);
    expect(inputMode.current).toBe('pointer');
    heard('pointercancel', 'touch');
    vi.advanceTimersByTime(0);
    expect(inputMode.current).toBe('touch');
  });
});
