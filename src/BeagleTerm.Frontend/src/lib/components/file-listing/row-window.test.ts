import { describe, it, expect } from 'vitest';
import { covers, windowAround, windowFor } from './row-window';

describe('row window', () => {
  it('renders the rows on screen and the overscan either side', () => {
    // Rows start 1,000 px above the viewport top: rows 50..(50 + 600/20) are on screen.
    expect(windowFor(10_000, 20, -1000, 0, 600, 10)).toEqual({ start: 40, end: 90 });
  });

  it('clamps to the listing at both ends', () => {
    expect(windowFor(100, 20, 500, 0, 600, 10)).toEqual({ start: 0, end: 15 });
    expect(windowFor(100, 20, -10_000, 0, 600, 10)).toEqual({ start: 100, end: 100 });
    expect(windowFor(100, 20, -1900, 0, 600, 10)).toEqual({ start: 85, end: 100 });
  });

  it('answers a first window before any row was measured', () => {
    expect(windowFor(10_000, 0, 0, 0, 600, 10)).toEqual({ start: 0, end: 20 });
  });

  it('keeps the window until the viewport reaches past what it rendered', () => {
    const cur = windowFor(10_000, 20, -1000, 0, 600, 10); // 40..90, on screen 50..80
    expect(covers(cur, windowFor(10_000, 20, -1100, 0, 600, 10), 10_000, 10)).toBe(true); // on screen 55..85
    expect(covers(cur, windowFor(10_000, 20, -1300, 0, 600, 10), 10_000, 10)).toBe(false); // on screen 65..95
    expect(covers(cur, windowFor(10_000, 20, -700, 0, 600, 10), 10_000, 10)).toBe(false); // on screen 35..65
  });

  it('drops a window the listing no longer fits', () => {
    expect(covers({ start: 0, end: 200 }, { start: 0, end: 100 }, 100, 10)).toBe(false);
  });

  it('a window around a row contains it', () => {
    for (const i of [0, 5, 500, 9_999]) {
      const w = windowAround(i, 10_000, 10);
      expect(w.start).toBeLessThanOrEqual(i);
      expect(w.end).toBeGreaterThan(i);
    }
    expect(windowAround(3, 5, 10)).toEqual({ start: 0, end: 5 });
  });
});
