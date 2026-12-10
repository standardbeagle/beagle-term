// @vitest-environment happy-dom
import { describe, it, expect, afterEach } from 'vitest';
import { highlightsQuestion, isOnScreen, placeQuestion, questionPlacement, type OnScreenDeps } from './question-placement';

const box = (r: Partial<{ width: number; height: number; top: number; left: number }> = {}) => {
  const width = r.width ?? 400, height = r.height ?? 300, top = r.top ?? 10, left = r.left ?? 10;
  return { width, height, top, left, bottom: top + height, right: left + width };
};
const visible: OnScreenDeps = { rect: () => box(), viewport: () => ({ width: 1280, height: 800 }) };

afterEach(() => { document.body.innerHTML = ''; });

function mountIn(html: string, selector = '#asker'): Element {
  document.body.innerHTML = html;
  return document.querySelector(selector)!;
}

describe('isOnScreen', () => {
  it('is true for a connected element with area inside the window', () => {
    expect(isOnScreen(mountIn('<div class="desktop-content"><div id="asker"></div></div>'), visible)).toBe(true);
  });

  it('is false for nothing, or an element no longer in the document', () => {
    expect(isOnScreen(null, visible)).toBe(false);
    expect(isOnScreen(document.createElement('div'), visible)).toBe(false);
  });

  it('is false on a desktop that is not the open tab', () => {
    expect(isOnScreen(mountIn('<div class="desktop-content hidden"><div id="asker"></div></div>'), visible)).toBe(false);
  });

  it('is false in a parked block, a hidden or inert region', () => {
    expect(isOnScreen(mountIn('<div class="exec-slot parked"><div id="asker"></div></div>'), visible)).toBe(false);
    expect(isOnScreen(mountIn('<div hidden><div id="asker"></div></div>'), visible)).toBe(false);
    expect(isOnScreen(mountIn('<div inert><div id="asker"></div></div>'), visible)).toBe(false);
    expect(isOnScreen(mountIn('<div aria-hidden="true"><div id="asker"></div></div>'), visible)).toBe(false);
  });

  it('is false with no area (collapsed) or outside the window', () => {
    const el = mountIn('<div id="asker"></div>');
    expect(isOnScreen(el, { ...visible, rect: () => box({ width: 0 }) })).toBe(false);
    expect(isOnScreen(el, { ...visible, rect: () => box({ top: 900 }) })).toBe(false);
    expect(isOnScreen(el, { ...visible, rect: () => box({ left: -500 }) })).toBe(false);
  });
});

describe('the placement rule', () => {
  it('answers on-screen askers in place and everything else in a dialog', () => {
    expect(questionPlacement(true)).toBe('in-place');
    expect(questionPlacement(false)).toBe('dialog');
    expect(placeQuestion(mountIn('<div id="asker"></div>'), visible)).toBe('in-place');
    expect(placeQuestion(mountIn('<div class="desktop-content hidden"><div id="asker"></div></div>'), visible)).toBe('dialog');
    expect(placeQuestion(undefined, visible)).toBe('dialog');
  });

  it('lights a waiting panel only while the user is somewhere else', () => {
    expect(highlightsQuestion('needs-input', false)).toBe(true);
    expect(highlightsQuestion('needs-input', true)).toBe(false);
    expect(highlightsQuestion('working', false)).toBe(false);
    expect(highlightsQuestion(undefined, false)).toBe(false);
  });
});
