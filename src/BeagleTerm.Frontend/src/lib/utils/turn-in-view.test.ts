// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

let report: (entries: { target: Element; isIntersecting: boolean }[]) => void;
let watched: Set<Element>;
let made: number;

beforeEach(() => {
  vi.resetModules();
  watched = new Set();
  made = 0;
  vi.stubGlobal('IntersectionObserver', class {
    constructor(cb: typeof report) { report = cb; made++; }
    observe(el: Element) { watched.add(el); }
    unobserve(el: Element) { watched.delete(el); }
  });
});
afterEach(() => vi.unstubAllGlobals());

describe('turnInView', () => {
  it('turns until the browser says the mark is out of view, and again once it is back', async () => {
    const { turnInView } = await import('./turn-in-view');
    const el = document.createElement('div');
    turnInView(el);
    expect(el.hasAttribute('data-out-of-view')).toBe(false);
    report([{ target: el, isIntersecting: false }]);
    expect(el.hasAttribute('data-out-of-view')).toBe(true);
    report([{ target: el, isIntersecting: false }, { target: el, isIntersecting: true }]);
    expect(el.hasAttribute('data-out-of-view')).toBe(false);
  });

  it('watches every mark with one observer, and forgets one that is gone', async () => {
    const { turnInView } = await import('./turn-in-view');
    const [a, b] = [document.createElement('div'), document.createElement('div')];
    const stop = turnInView(a);
    turnInView(b);
    expect(made).toBe(1);
    report([{ target: a, isIntersecting: false }]);
    stop?.();
    expect(watched).toEqual(new Set([b]));
    expect(a.hasAttribute('data-out-of-view')).toBe(false);
    report([{ target: a, isIntersecting: false }]); // one that was on its way when it stopped
    expect(a.hasAttribute('data-out-of-view')).toBe(false);
  });

  it('leaves a browser without the observer as it was', async () => {
    vi.stubGlobal('IntersectionObserver', undefined);
    const { turnInView } = await import('./turn-in-view');
    expect(turnInView(document.createElement('div'))).toBeUndefined();
  });
});
