// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  onRevealLatest, registerXtermBottom, requestRevealLatest, revealLatestAfterLayout, scrollToLatest,
  type RevealDeps
} from './reveal-latest';

/** A scroller whose metrics the test sets (happy-dom lays nothing out). */
function scroller(scrollHeight = 5000, clientHeight = 400): HTMLElement {
  const el = document.createElement('div');
  let top = 0;
  Object.defineProperty(el, 'scrollHeight', { get: () => scrollHeight, configurable: true });
  Object.defineProperty(el, 'clientHeight', { get: () => clientHeight, configurable: true });
  Object.defineProperty(el, 'scrollTop', {
    get: () => top,
    set: (v: number) => { top = Math.max(0, Math.min(v, scrollHeight - clientHeight)); },
    configurable: true
  });
  el.append(document.createElement('section'));
  document.body.append(el);
  return el;
}

/** Frames, timers and resize callbacks the test runs by hand. */
function manualDeps() {
  const frames: Array<() => void> = [];
  const timers: Array<{ cb: () => void; cleared: boolean }> = [];
  const observers: Array<{ cb: () => void; observed: Element[]; disconnected: boolean }> = [];
  const deps: RevealDeps = {
    raf: (cb) => { frames.push(cb); },
    setTimeout: (cb) => { const t = { cb, cleared: false }; timers.push(t); return t; },
    clearTimeout: (h) => { (h as { cleared: boolean }).cleared = true; },
    ResizeObserver: class {
      o: { cb: () => void; observed: Element[]; disconnected: boolean };
      constructor(cb: () => void) { this.o = { cb, observed: [], disconnected: false }; observers.push(this.o); }
      observe(el: Element) { this.o.observed.push(el); }
      disconnect() { this.o.disconnected = true; }
    }
  };
  const frame = () => { const run = frames.splice(0); for (const f of run) f(); };
  const resize = () => { for (const o of observers) if (!o.disconnected) o.cb(); };
  const elapse = () => { for (const t of timers) if (!t.cleared) t.cb(); };
  return { deps, frame, resize, elapse, observers };
}

afterEach(() => { document.body.innerHTML = ''; });

describe('scrollToLatest', () => {
  it('puts the scroller at its bottom and every xterm inside it at its own', () => {
    const el = scroller();
    const inside = document.createElement('div');
    el.firstElementChild!.append(inside);
    const outside = document.createElement('div');
    document.body.append(outside);
    const inBottom = vi.fn();
    const outBottom = vi.fn();
    const offIn = registerXtermBottom(inside, inBottom);
    const offOut = registerXtermBottom(outside, outBottom);

    scrollToLatest(el);

    expect(el.scrollTop).toBe(5000 - 400);
    expect(inBottom).toHaveBeenCalledTimes(1);
    expect(outBottom).not.toHaveBeenCalled();
    offIn(); offOut();
    scrollToLatest(el);
    expect(inBottom).toHaveBeenCalledTimes(1);
  });
});

describe('revealLatestAfterLayout', () => {
  it('scrolls nothing before layout: only after the second frame', () => {
    const el = scroller();
    const { deps, frame } = manualDeps();
    revealLatestAfterLayout(() => el, undefined, 800, deps);
    expect(el.scrollTop).toBe(0);
    frame();
    expect(el.scrollTop).toBe(0);
    frame();
    expect(el.scrollTop).toBe(4600);
  });

  it('asks for the scroller when it scrolls, not when it was requested (the panel changes on the click)', () => {
    const before = scroller();
    const after = scroller(3000, 300);
    let current = before;
    const { deps, frame } = manualDeps();
    const revealed: HTMLElement[] = [];
    revealLatestAfterLayout(() => current, (e) => revealed.push(e), 800, deps);
    current = after;
    frame(); frame();
    expect(after.scrollTop).toBe(2700);
    expect(before.scrollTop).toBe(0);
    expect(revealed).toEqual([after]);
  });

  it('keeps the bottom through size changes in the settle window, then lets go', () => {
    const el = scroller();
    const { deps, frame, resize, elapse, observers } = manualDeps();
    revealLatestAfterLayout(() => el, undefined, 800, deps);
    frame(); frame();
    expect(observers[0].observed).toContain(el);
    expect(observers[0].observed).toContain(el.firstElementChild);

    el.scrollTop = 100; // the block grew (an xterm fitted itself) and the bottom moved
    resize();
    expect(el.scrollTop).toBe(4600);

    elapse();
    expect(observers[0].disconnected).toBe(true);
    el.scrollTop = 100;
    resize();
    expect(el.scrollTop).toBe(100);
  });

  it('does not fight the user: a wheel in the scroller ends it', () => {
    const el = scroller();
    const { deps, frame, resize } = manualDeps();
    revealLatestAfterLayout(() => el, undefined, 800, deps);
    frame(); frame();
    el.dispatchEvent(new Event('wheel'));
    el.scrollTop = 100;
    resize();
    expect(el.scrollTop).toBe(100);
  });

  it('a named block: its end comes into view, not the end of the console under it', () => {
    const el = scroller();
    const block = document.createElement('div');
    block.setAttribute('data-execution-id', 'asking');
    const into = vi.fn();
    block.scrollIntoView = into;
    el.prepend(block);
    const { deps, frame } = manualDeps();
    const followed = vi.fn();
    revealLatestAfterLayout(() => el, followed, 800, deps, 'asking');
    frame(); frame();
    expect(into).toHaveBeenCalledWith({ block: 'end' });
    expect(el.scrollTop).toBe(0);
    expect(followed).not.toHaveBeenCalled();
  });

  it('a cancel before layout scrolls nothing', () => {
    const el = scroller();
    const { deps, frame } = manualDeps();
    const cancel = revealLatestAfterLayout(() => el, undefined, 800, deps);
    frame();
    cancel();
    frame();
    expect(el.scrollTop).toBe(0);
  });
});

describe('requestRevealLatest', () => {
  it('reaches the listeners subscribed at the time, and none after they leave', () => {
    const seen = vi.fn();
    const off = onRevealLatest(seen);
    requestRevealLatest('d1', 'p1');
    expect(seen).toHaveBeenCalledWith({ desktopId: 'd1', processId: 'p1' });
    off();
    requestRevealLatest('d1', 'p1');
    expect(seen).toHaveBeenCalledTimes(1);
  });
});
