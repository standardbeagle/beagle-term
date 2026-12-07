import { describe, it, expect } from 'vitest';
import { dragAxis, EDGE_PX, swipeDismisses, swipeMayStart } from './swipe-dismiss';

describe('swipe to clear an inbox row', () => {
  it('never starts in the edge bands Android’s back gesture owns', () => {
    expect(swipeMayStart(5, 400)).toBe(false);
    expect(swipeMayStart(EDGE_PX, 400)).toBe(false);
    expect(swipeMayStart(400 - 10, 400)).toBe(false);
    expect(swipeMayStart(200, 400)).toBe(true);
  });

  it('reads a drag as sideways only when it clearly is; a vertical one is the page’s scroll', () => {
    expect(dragAxis(3, 4)).toBe('pending');
    expect(dragAxis(40, 5)).toBe('x');
    expect(dragAxis(-40, 10)).toBe('x');
    expect(dragAxis(10, 40)).toBe('y');
    expect(dragAxis(20, 18)).toBe('y');
  });

  it('clears past a third of the row or 96px, either way; a short drag springs back', () => {
    expect(swipeDismisses(100, 360)).toBe(true);
    expect(swipeDismisses(-100, 360)).toBe(true);
    expect(swipeDismisses(60, 360)).toBe(false);
    expect(swipeDismisses(80, 200)).toBe(true);
  });
});
