import { describe, it, expect } from 'vitest';
import {
  canGrow,
  canShrink,
  clampFont,
  createPinch,
  fitFontPx,
  loadFont,
  MAX_FONT_PX,
  MIN_FONT_PX,
  pinchFont,
  saveFont,
  stepFont,
  ZOOM_STORAGE_KEY,
  type TermFontSize
} from './term-zoom';
import { viewportBox } from './visual-viewport';

function memoryStore() {
  const m = new Map<string, string>();
  return {
    map: m,
    getItem: (k: string) => m.get(k) ?? null,
    setItem: (k: string, v: string) => void m.set(k, v),
    removeItem: (k: string) => void m.delete(k)
  };
}

describe('terminal text size', () => {
  it('clamps a chosen size to 8–28px', () => {
    expect(clampFont(2)).toBe(MIN_FONT_PX);
    expect(clampFont(99)).toBe(MAX_FONT_PX);
    expect(clampFont(13)).toBe(13);
  });

  it('fits the desktop’s columns to the phone’s width (a wide terminal fits below the smallest size a user picks)', () => {
    expect(fitFontPx(372, 50)).toBeCloseTo(12, 5);
    expect(fitFontPx(372, 120)).toBe(5);
    expect(fitFontPx(372, 400)).toBe(4);
    expect(fitFontPx(2000, 10)).toBe(MAX_FONT_PX);
  });

  it('A+ steps up in whole pixels from what is drawn, starting at 8px from a tiny fit, and stops at 28px', () => {
    const fit = 5;
    let size: TermFontSize = null;
    size = stepFont(size, fit, 1);
    expect(size).toBe(8);
    size = stepFont(size, fit, 1);
    expect(size).toBe(9);
    expect(stepFont(null, 9.6, 1)).toBe(10);
    expect(stepFont(27, fit, 1)).toBe(28);
    expect(stepFont(28, fit, 1)).toBe(28);
    expect(canGrow(28, fit)).toBe(false);
    expect(canGrow(null, fit)).toBe(true);
  });

  it('A− steps down and lands on fit (null) below 8px or at the fit', () => {
    expect(stepFont(10, 5, -1)).toBe(9);
    expect(stepFont(8, 5, -1)).toBeNull();
    expect(stepFont(11, 10.4, -1)).toBeNull();
    expect(stepFont(null, 5, -1)).toBeNull();
    expect(canShrink(null)).toBe(false);
    expect(canShrink(9)).toBe(true);
  });

  it('a pinch scales from where it started, clamped; pinched in past the fit it is fit again', () => {
    expect(pinchFont(10, 100, 200, 5)).toBe(20);
    expect(pinchFont(10, 100, 1000, 5)).toBe(MAX_FONT_PX);
    expect(pinchFont(10, 100, 70, 5)).toBe(MIN_FONT_PX);
    expect(pinchFont(10, 100, 40, 5)).toBeNull();
    expect(pinchFont(10, 0, 40, 5)).toBeNull();
  });

  it('a two-finger pinch applies while moving and commits once on release; one finger is left to scroll', () => {
    let drawn = 6;
    const applied: TermFontSize[] = [];
    const committed: TermFontSize[] = [];
    const pinch = createPinch({ current: () => drawn, fit: () => 6, apply: (s) => applied.push(s), commit: (s) => committed.push(s) });
    const pts = (gap: number) => [{ clientX: 100, clientY: 100 }, { clientX: 100 + gap, clientY: 100 }];

    pinch.start([{ clientX: 1, clientY: 1 }]);
    expect(pinch.move([{ clientX: 5, clientY: 9 }])).toBe(false);
    expect(pinch.active).toBe(false);

    pinch.start(pts(100));
    expect(pinch.move(pts(200))).toBe(true);
    expect(pinch.move(pts(200))).toBe(true);
    expect(pinch.move(pts(300))).toBe(true);
    expect(applied).toEqual([12, 18]);
    pinch.end([{ clientX: 100, clientY: 100 }]);
    expect(committed).toEqual([18]);
    expect(pinch.active).toBe(false);

    // A pinch that never moved commits nothing.
    drawn = 18;
    pinch.start(pts(100));
    pinch.end([]);
    expect(committed).toEqual([18]);
  });

  it('remembers the size on this device; fit forgets it; anything unreadable is fit', () => {
    const store = memoryStore();
    expect(loadFont(store)).toBeNull();
    saveFont(14, store);
    expect(store.map.get(ZOOM_STORAGE_KEY)).toBe('14');
    expect(loadFont(store)).toBe(14);
    saveFont(null, store);
    expect(store.map.has(ZOOM_STORAGE_KEY)).toBe(false);
    store.setItem(ZOOM_STORAGE_KEY, 'huge');
    expect(loadFont(store)).toBeNull();
    store.setItem(ZOOM_STORAGE_KEY, '200');
    expect(loadFont(store)).toBe(MAX_FONT_PX);
    const broken = { getItem: () => { throw new Error('denied'); }, setItem: () => { throw new Error('quota'); }, removeItem: () => {} };
    expect(loadFont(broken)).toBeNull();
    expect(() => saveFont(12, broken)).not.toThrow();
  });
});

describe('the terminal view and the on-screen keyboard', () => {
  it('follows the visual viewport when the keyboard (or a page zoom) shrinks it, and leaves the stylesheet alone otherwise', () => {
    expect(viewportBox({ height: 800, offsetTop: 0 }, 800)).toBeNull();
    expect(viewportBox({ height: 480, offsetTop: 0 }, 800)).toEqual({ top: 0, height: 480 });
    expect(viewportBox({ height: 400.4, offsetTop: 120.6 }, 800)).toEqual({ top: 121, height: 400 });
    expect(viewportBox(null, 800)).toBeNull();
    expect(viewportBox({ height: 0, offsetTop: 0 }, 800)).toBeNull();
  });
});
