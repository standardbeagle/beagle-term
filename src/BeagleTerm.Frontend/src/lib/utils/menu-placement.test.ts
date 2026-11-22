import { describe, expect, it } from 'vitest';
import { placeMenu } from './menu-placement';

const viewport = { viewportWidth: 1000, viewportHeight: 800 };

describe('placeMenu', () => {
  it('opens down and right of the click when it fits', () => {
    expect(placeMenu({ x: 100, y: 100, width: 200, height: 150, ...viewport })).toEqual({ left: 100, top: 100 });
  });

  it('opens upward from a click near the bottom (the taskbar)', () => {
    expect(placeMenu({ x: 100, y: 790, width: 200, height: 150, ...viewport })).toEqual({ left: 100, top: 640 });
  });

  it('opens leftward from a click near the right edge', () => {
    expect(placeMenu({ x: 950, y: 100, width: 200, height: 150, ...viewport })).toEqual({ left: 750, top: 100 });
  });

  it('pushes a menu that fits neither way against the edge it would cross', () => {
    expect(placeMenu({ x: 100, y: 400, width: 200, height: 790, ...viewport })).toEqual({ left: 100, top: 6 });
  });

  it('keeps the margin: a menu ending exactly at it stays, one pixel past it flips', () => {
    expect(placeMenu({ x: 100, y: 646, width: 200, height: 150, ...viewport }).top).toBe(646);
    expect(placeMenu({ x: 100, y: 647, width: 200, height: 150, ...viewport }).top).toBe(497);
  });
});
