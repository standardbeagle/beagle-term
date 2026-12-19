import { describe, it, expect } from 'vitest';
import { isZoomable } from './image-zoom';

describe('isZoomable', () => {
  const n = { w: 800, h: 600 };

  it('a fitted image shown at its own size offers no zoom', () => {
    expect(isZoomable({ natural: n, shown: { w: 800, h: 600 }, zoom: 'fit' })).toBe(false);
    // Sub-pixel layout rounding is not a scale.
    expect(isZoomable({ natural: n, shown: { w: 799.5, h: 600.4 }, zoom: 'fit' })).toBe(false);
  });

  it('fit scaling a large image down, or a small icon up, offers zoom', () => {
    expect(isZoomable({ natural: { w: 4000, h: 3000 }, shown: { w: 1200, h: 900 }, zoom: 'fit' })).toBe(true);
    expect(isZoomable({ natural: { w: 16, h: 16 }, shown: { w: 256, h: 256 }, zoom: 'fit' })).toBe(true);
  });

  it('follows the pane: the same image becomes zoomable when the viewer shrinks below it', () => {
    expect(isZoomable({ natural: n, shown: { w: 800, h: 600 }, zoom: 'fit' })).toBe(false);
    expect(isZoomable({ natural: n, shown: { w: 640, h: 480 }, zoom: 'fit' })).toBe(true);
  });

  it('keeps the controls while the user is zoomed, until they are back at fit', () => {
    expect(isZoomable({ natural: n, shown: { w: 800, h: 600 }, zoom: 1 })).toBe(true);
    expect(isZoomable({ natural: n, shown: { w: 1000, h: 750 }, zoom: 1.25 })).toBe(true);
  });

  it('nothing before the image loads or is laid out, and nothing for an image with no intrinsic size', () => {
    expect(isZoomable({ natural: null, shown: null, zoom: 'fit' })).toBe(false);
    expect(isZoomable({ natural: n, shown: null, zoom: 'fit' })).toBe(false);
    // An SVG with only a viewBox reports 0 × 0: it is drawn to fit and has no actual size to toggle to.
    expect(isZoomable({ natural: { w: 0, h: 0 }, shown: { w: 500, h: 500 }, zoom: 'fit' })).toBe(false);
  });
});
