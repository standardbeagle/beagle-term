import { describe, it, expect } from 'vitest';
import { classifySwipe, swipeAxis, SWIPE_SLOP_PX } from './swipe-gesture';

describe('swipeAxis', () => {
  it('waits past the slop, then reads sideways only when it clearly dominates', () => {
    expect(swipeAxis(SWIPE_SLOP_PX - 1, 0)).toBe('pending');
    expect(swipeAxis(40, 10)).toBe('x');
    expect(swipeAxis(30, 25)).toBe('y');
    expect(swipeAxis(2, -40)).toBe('y');
  });
});

describe('classifySwipe', () => {
  const width = 360;
  it('left is next, right is previous, past the distance threshold', () => {
    expect(classifySwipe({ dx: -80, dy: 5, ms: 400, width, axis: 'x' })).toBe('left');
    expect(classifySwipe({ dx: 80, dy: 5, ms: 400, width, axis: 'x' })).toBe('right');
  });

  it('short and slow springs back', () => {
    expect(classifySwipe({ dx: -40, dy: 0, ms: 400, width, axis: 'x' })).toBeNull();
  });

  it('a short quick flick pages', () => {
    expect(classifySwipe({ dx: -40, dy: 0, ms: 50, width, axis: 'x' })).toBe('left');
  });

  it('a narrow panel needs a quarter of its width', () => {
    expect(classifySwipe({ dx: -45, dy: 0, ms: 400, width: 160, axis: 'x' })).toBe('left');
  });

  it('up only as a flick; a slow drag up is a scroll, down is always a scroll', () => {
    expect(classifySwipe({ dx: 0, dy: -100, ms: 120, width, axis: 'y' })).toBe('up');
    expect(classifySwipe({ dx: 0, dy: -100, ms: 800, width, axis: 'y' })).toBeNull();
    expect(classifySwipe({ dx: 0, dy: 100, ms: 100, width, axis: 'y' })).toBeNull();
  });
});
