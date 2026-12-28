// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPageVisibility, whileVisible, type VisibilitySource } from './page-visibility.svelte';

/** A visibility source the test turns on and off, as the host's minimize/restore does. */
function source(initial: boolean) {
  let visible = initial;
  const listeners = new Set<(v: boolean) => void>();
  const s: VisibilitySource & { set(v: boolean): void } = {
    isVisible: () => visible,
    subscribe(l) { listeners.add(l); return () => listeners.delete(l); },
    set(v) { visible = v; for (const l of [...listeners]) l(v); },
  };
  return s;
}

describe('whileVisible', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('ticks on its period while the page can be seen', () => {
    const tick = vi.fn();
    const stop = whileVisible(tick, 1000, source(true));
    vi.advanceTimersByTime(3500);
    expect(tick).toHaveBeenCalledTimes(3);
    stop();
  });

  it('holds no timer at all while minimized, and ticks once on coming back', () => {
    const tick = vi.fn();
    const s = source(true);
    const stop = whileVisible(tick, 1000, s);
    s.set(false);
    expect(vi.getTimerCount()).toBe(0);
    vi.advanceTimersByTime(60_000);
    expect(tick).not.toHaveBeenCalled();
    s.set(true);
    expect(tick).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1000);
    expect(tick).toHaveBeenCalledTimes(2);
    stop();
  });

  it('starts dormant when the page starts hidden, and stop() leaves nothing behind', () => {
    const tick = vi.fn();
    const s = source(false);
    const stop = whileVisible(tick, 1000, s);
    expect(vi.getTimerCount()).toBe(0);
    s.set(true);
    stop();
    expect(vi.getTimerCount()).toBe(0);
    s.set(false);
    s.set(true);
    expect(tick).toHaveBeenCalledTimes(1);
  });
});

describe('what the host says', () => {
  /** A document of its own, so that nothing here reaches the test's. */
  function page() {
    const doc = document.implementation.createHTMLDocument();
    // A document in no window counts as hidden.
    Object.defineProperty(doc, 'hidden', { value: false });
    const visibility = createPageVisibility(doc);
    visibility.start();
    return { doc, visibility, dormant: () => doc.documentElement.hasAttribute('data-dormant') };
  }

  it('behind the lock screen nobody can see the page, and it is dormant', () => {
    const { visibility, dormant } = page();
    const heard = vi.fn();
    visibility.subscribe(heard);
    visibility.hostSays({ locked: true });
    expect(visibility.isVisible()).toBe(false);
    expect(dormant()).toBe(true);
    visibility.hostSays({ locked: false });
    expect(visibility.isVisible()).toBe(true);
    expect(dormant()).toBe(false);
    expect(heard.mock.calls).toEqual([[false], [true]]);
  });

  it('a window minimized before the screen was locked is still minimized after the unlock', () => {
    const { visibility } = page();
    visibility.hostSays({ minimized: true });
    visibility.hostSays({ locked: true });
    visibility.hostSays({ locked: false });
    expect(visibility.isVisible()).toBe(false);
    visibility.hostSays({ minimized: false });
    expect(visibility.isVisible()).toBe(true);
  });

  it('tells a locked window from one that is out of sight anyway', () => {
    const { visibility } = page();
    expect(visibility.onlyLocked()).toBe(false);
    visibility.hostSays({ locked: true });
    expect(visibility.onlyLocked()).toBe(true);
    visibility.hostSays({ minimized: true });
    expect(visibility.onlyLocked()).toBe(false);
  });

  it('a window restored behind the lock screen stays dormant until the unlock', () => {
    const { visibility } = page();
    visibility.hostSays({ minimized: true });
    visibility.hostSays({ locked: true });
    visibility.hostSays({ minimized: false });
    expect(visibility.isVisible()).toBe(false);
    visibility.hostSays({ locked: false });
    expect(visibility.isVisible()).toBe(true);
  });

  it.each(['pointerdown', 'keydown', 'wheel', 'touchstart'])('a %s wakes a page whose unlock was never told', (type) => {
    const { doc, visibility } = page();
    visibility.hostSays({ locked: true });
    doc.body.dispatchEvent(new Event(type, { bubbles: true }));
    expect(visibility.isVisible()).toBe(true);
    // The next lock counts again.
    visibility.hostSays({ locked: true });
    expect(visibility.isVisible()).toBe(false);
  });

  it('touching it does not undo a minimize', () => {
    const { doc, visibility } = page();
    visibility.hostSays({ minimized: true, locked: true });
    doc.body.dispatchEvent(new Event('keydown', { bubbles: true }));
    expect(visibility.isVisible()).toBe(false);
  });
});
