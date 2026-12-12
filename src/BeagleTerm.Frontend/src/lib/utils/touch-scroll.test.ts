import { describe, expect, it } from 'vitest';
import { createTouchScroll, flingSchedule, terminalDrawsItsOwnScroll, terminalTakesDrag, FLING_MAX_NOTCHES, NOTCH_PX, SLOP_PX, type WheelDirection } from './touch-scroll';

const pt = (x: number, y: number) => [{ clientX: x, clientY: y }];

function rig(claim: (d: WheelDirection) => boolean = () => true) {
  const notches: WheelDirection[] = [];
  const timers: Array<{ fn: () => void; ms: number }> = [];
  let t = 0;
  const tracker = createTouchScroll({
    claim,
    notch: (d) => notches.push(d),
    setTimer: (fn, ms) => timers.push({ fn, ms }),
    clearTimer: () => {},
    now: () => t
  });
  return { tracker, notches, timers, advance: (ms: number) => (t += ms) };
}

describe('touch → wheel notches', () => {
  it('a finger moving down is wheel UP, one notch per NOTCH_PX of travel (the slop counts)', () => {
    const r = rig();
    r.tracker.start(pt(50, 100));
    for (let y = 104; y <= 100 + NOTCH_PX * 3; y += 4) {
      r.advance(200); // slow: no fling
      r.tracker.move(pt(50, y));
    }
    r.tracker.end([]);
    expect(r.notches).toEqual(['up', 'up', 'up']);
    expect(r.timers).toEqual([]);
  });

  it('a finger moving up is wheel DOWN, and a reversal starts counting afresh', () => {
    const r = rig();
    r.tracker.start(pt(50, 300));
    r.advance(50);
    expect(r.tracker.move(pt(50, 300 - NOTCH_PX - 1))).toBe(true);
    r.advance(50);
    r.tracker.move(pt(50, 300 - NOTCH_PX - 1 + 10)); // back down 10: not yet a notch the other way
    expect(r.notches).toEqual(['down']);
  });

  it('leaves a tap, a hold and a sideways drag alone', () => {
    const r = rig();
    r.tracker.start(pt(50, 100));
    expect(r.tracker.move(pt(50 + SLOP_PX - 1, 100))).toBe(false);
    r.tracker.end([]);
    r.tracker.start(pt(50, 100));
    for (let x = 60; x < 300; x += 20) expect(r.tracker.move(pt(x, 100 + (x - 50) / 4))).toBe(false);
    r.tracker.end([]);
    expect(r.notches).toEqual([]);
  });

  it('two fingers are a pinch, never a scroll', () => {
    const r = rig();
    r.tracker.start([...pt(50, 100), ...pt(150, 200)]);
    for (let i = 1; i < 10; i++) expect(r.tracker.move([...pt(50, 100 - i * 10), ...pt(150, 200 + i * 10)])).toBe(false);
    r.tracker.end(pt(150, 290));
    r.tracker.move(pt(150, 400)); // the finger left over moving: still not a scroll
    expect(r.notches).toEqual([]);
  });

  it('a drag the caller does not claim is left to the browser, and notching starts at the edge', () => {
    let atEdge = false;
    const r = rig(() => atEdge);
    r.tracker.start(pt(50, 100));
    r.tracker.move(pt(50, 140));
    expect(r.tracker.move(pt(50, 200))).toBe(false);
    atEdge = true;
    expect(r.tracker.move(pt(50, 200 + NOTCH_PX))).toBe(true);
    expect(r.notches).toEqual(['up']);
  });

  it('a fast release keeps scrolling, decelerating, bounded; a slow one does not', () => {
    const r = rig();
    r.tracker.start(pt(50, 500));
    for (let i = 1; i <= 5; i++) {
      r.advance(10);
      r.tracker.move(pt(50, 500 - i * 20)); // 2 px/ms upward
    }
    r.tracker.end([]);
    expect(r.timers.length).toBeGreaterThan(0);
    expect(r.timers.length).toBeLessThanOrEqual(FLING_MAX_NOTCHES);
    const gaps = r.timers.map((t, i) => t.ms - (r.timers[i - 1]?.ms ?? 0));
    // Decelerating: each gap at least the one before (to the ms the delays are rounded to).
    for (let i = 1; i < gaps.length; i++) expect(gaps[i]).toBeGreaterThanOrEqual(gaps[i - 1] - 1);
    expect(gaps.at(-1)!).toBeGreaterThan(gaps[0]);
    const before = r.notches.length;
    for (const t of r.timers) t.fn();
    expect(r.notches.slice(before).every((d) => d === 'down')).toBe(true);
    expect(flingSchedule(0.1).delays).toEqual([]);
    expect(flingSchedule(-3).direction).toBe('down');
  });
});

describe('which xterm drags go to the program', () => {
  const term = (type: string, mouse: string) => ({ buffer: { active: { type } }, modes: { mouseTrackingMode: mouse } });
  it('the alternate screen, or mouse reporting that includes the wheel', () => {
    expect(terminalDrawsItsOwnScroll(term('alternate', 'none'))).toBe(true);
    expect(terminalDrawsItsOwnScroll(term('normal', 'any'))).toBe(true);
    expect(terminalDrawsItsOwnScroll(term('normal', 'vt200'))).toBe(true);
    expect(terminalDrawsItsOwnScroll(term('normal', 'drag'))).toBe(true);
    expect(terminalDrawsItsOwnScroll(term('normal', 'x10'))).toBe(false);
    expect(terminalDrawsItsOwnScroll(term('normal', 'none'))).toBe(false);
  });
});

describe('which drags a desktop terminal takes', () => {
  const t = (type: string, mouse: string, viewportY: number, baseY: number) => ({
    buffer: { active: { type, viewportY, baseY } },
    modes: { mouseTrackingMode: mouse }
  });

  it('every vertical drag over a program that takes the wheel', () => {
    expect(terminalTakesDrag(t('alternate', 'none', 0, 0), 'up')).toBe(true);
    expect(terminalTakesDrag(t('normal', 'any', 0, 0), 'down')).toBe(true);
  });

  it('in the normal buffer, only while the scrollback can move that way; at an end the page scrolls', () => {
    expect(terminalTakesDrag(t('normal', 'none', 50, 100), 'up')).toBe(true);
    expect(terminalTakesDrag(t('normal', 'none', 50, 100), 'down')).toBe(true);
    expect(terminalTakesDrag(t('normal', 'none', 100, 100), 'down')).toBe(false);
    expect(terminalTakesDrag(t('normal', 'none', 0, 100), 'up')).toBe(false);
    expect(terminalTakesDrag(t('normal', 'none', 0, 0), 'up')).toBe(false);
  });
});
