import { describe, it, expect } from 'vitest';
import { EDGES, FLOAT_MIN_HEIGHT, FLOAT_MIN_WIDTH, firstRect, fitRect, moveRect, parseRect, resizeRect } from './floating-rect';

const room = { width: 1400, height: 800 };
const r = { left: 600, top: 100, width: 500, height: 400 };
const inside = (x: typeof r, w = room) => x.left >= 0 && x.top >= 0 && x.left + x.width <= w.width && x.top + x.height <= w.height;

describe('a panel popped out over the window', () => {
  it('moves with the pointer and stops at the window', () => {
    expect(moveRect(r, -50, 20, room)).toEqual({ ...r, left: 550, top: 120 });
    expect(moveRect(r, 9999, 9999, room)).toEqual({ ...r, left: 900, top: 400 });
    expect(moveRect(r, -9999, -9999, room)).toEqual({ ...r, left: 0, top: 0 });
  });

  it('resizes at every edge and corner with the opposite side held', () => {
    for (const edge of EDGES) for (const d of [-9999, -40, 40, 9999]) {
      const to = resizeRect(r, edge, d, d, room);
      expect(inside(to), `${edge} ${d}`).toBe(true);
      expect(to.width).toBeGreaterThanOrEqual(FLOAT_MIN_WIDTH);
      expect(to.height).toBeGreaterThanOrEqual(FLOAT_MIN_HEIGHT);
      if (!edge.includes('w')) expect(to.left, `${edge} ${d}`).toBe(r.left);
      if (!edge.includes('n')) expect(to.top, `${edge} ${d}`).toBe(r.top);
      if (!edge.includes('e')) expect(to.left + to.width, `${edge} ${d}`).toBe(r.left + r.width);
      if (!edge.includes('s')) expect(to.top + to.height, `${edge} ${d}`).toBe(r.top + r.height);
    }
  });

  it('is brought into a window that became smaller, and fits one smaller than its least size', () => {
    expect(inside(fitRect(r, { width: 700, height: 420 }), { width: 700, height: 420 })).toBe(true);
    expect(fitRect(r, { width: 280, height: 160 })).toEqual({ left: 0, top: 0, width: 280, height: 160 });
    expect(inside(firstRect({ width: 360, height: 300 }), { width: 360, height: 300 })).toBe(true);
  });

  it('reads back only a rect', () => {
    expect(parseRect(JSON.stringify(r))).toEqual(r);
    for (const bad of [null, '', 'x', 'null', '{"left":1}', '{"left":1,"top":2,"width":"3","height":4}']) expect(parseRect(bad)).toBeNull();
  });
});
