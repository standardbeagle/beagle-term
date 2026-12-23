import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  attachStickToBottom,
  initialStickState,
  isNearBottom,
  onContentResize,
  onJumpToEnd,
  onScroll,
  onUserScrollUp,
  STICK_THRESHOLD_PX,
  type ScrollMetrics,
} from './stick-to-bottom';

const m = (scrollTop: number, scrollHeight = 1000, clientHeight = 200): ScrollMetrics =>
  ({ scrollTop, scrollHeight, clientHeight });

describe('stick-to-bottom decisions', () => {
  it('counts the last 40px as the end', () => {
    expect(isNearBottom(m(800))).toBe(true);
    expect(isNearBottom(m(800 - STICK_THRESHOLD_PX))).toBe(true);
    expect(isNearBottom(m(800 - STICK_THRESHOLD_PX - 1))).toBe(false);
  });

  it('pins on every content change while following', () => {
    const r = onContentResize(initialStickState(), m(800, 1400));
    expect(r.pin).toBe(true);
    expect(r.state.following).toBe(true);
  });

  it('a scroll UP away from the end stops following', () => {
    let s = onScroll(initialStickState(), m(800));
    s = onScroll(s, m(500));
    expect(s.following).toBe(false);
  });

  it('content growing under a pinned view is not the reader leaving', () => {
    // The view sat at 800 of 1000; content grew to 1400 before the pin, so the scroll event
    // reports a position far from the end — but it did not move up.
    let s = onScroll(initialStickState(), m(800));
    s = onScroll(s, m(800, 1400));
    expect(s.following).toBe(true);
  });

  it('a clamp as content shrinks keeps following', () => {
    let s = onScroll(initialStickState(), m(800, 1000));
    s = onScroll(s, m(600, 800)); // fold collapsed: scrollTop clamped, still at the end
    expect(s.following).toBe(true);
  });

  it('a shrink and a growth before the scroll event is delivered keep following', () => {
    let s = onContentResize(onScroll(initialStickState(), m(800)), m(800)).state;
    s = onScroll(s, m(780, 1600)); // clamped 20px up by the shrink, then the block grew
    expect(s.following).toBe(true);
    // The reader's own small step, nothing resized.
    let r = onContentResize({ ...initialStickState(), lastScrollTop: 300 }, m(300)).state;
    r = onScroll(r, m(280));
    expect(r.following).toBe(false);
  });

  it('once scrolled up, growth does not pin and is reported as unseen', () => {
    let s = onScroll(onScroll(initialStickState(), m(800)), m(300));
    const r = onContentResize(s, m(300, 1600));
    expect(r.pin).toBe(false);
    expect(r.state.unseen).toBe(true);
    s = r.state;
    expect(s.following).toBe(false);
  });

  it('scrolling back to the end resumes following and clears unseen', () => {
    let s = { ...initialStickState(), following: false, unseen: true, lastScrollTop: 300 };
    s = onScroll(s, m(1390, 1600));
    expect(s.following).toBe(true);
    expect(s.unseen).toBe(false);
  });

  it('a wheel up stops following at once, unless there is nothing to scroll', () => {
    expect(onUserScrollUp(initialStickState(), m(800)).following).toBe(false);
    expect(onUserScrollUp(initialStickState(), m(0, 100, 200)).following).toBe(true);
  });

  it('the first small step of a scroll up does not resume following', () => {
    let s = onUserScrollUp(onScroll(initialStickState(), m(800)), m(800));
    s = onScroll(s, m(790)); // a smooth scroll's first frame, still within the threshold
    expect(s.following).toBe(false);
    s = onScroll(s, m(795)); // back down, near the end
    expect(s.following).toBe(true);
  });

  it('jumping to the end resumes following', () => {
    const s = onJumpToEnd({ ...initialStickState(), following: false, unseen: true }, m(100));
    expect(s).toMatchObject({ following: true, unseen: false });
  });
});

describe('attachStickToBottom', () => {
  afterEach(() => vi.unstubAllGlobals());

  /** A scroll container with settable metrics; scrollTop clamps as a browser's does. */
  function fakeEl() {
    const listeners = new Map<string, (e: unknown) => void>();
    const el = {
      scrollHeight: 1000,
      clientHeight: 200,
      _top: 0,
      get scrollTop() { return this._top; },
      set scrollTop(v: number) { this._top = Math.max(0, Math.min(v, this.scrollHeight - this.clientHeight)); },
      children: [] as unknown[],
      addEventListener: (t: string, f: (e: unknown) => void) => listeners.set(t, f),
      removeEventListener: (t: string) => listeners.delete(t),
      fire: (t: string, e: unknown = {}) => listeners.get(t)?.(e),
    };
    return el;
  }

  function stubObservers() {
    const resize: Array<(entries?: Array<{ target: unknown }>) => void> = [];
    vi.stubGlobal('ResizeObserver', class {
      constructor(cb: (entries?: Array<{ target: unknown }>) => void) { resize.push(cb); }
      observe() {} unobserve() {} disconnect() {}
    });
    vi.stubGlobal('MutationObserver', undefined);
    return (...targets: unknown[]) => resize.forEach((cb) => cb(targets.map((target) => ({ target }))));
  }

  it('follows growth, stops on scroll up, and resumes on jumpToEnd', () => {
    const grow = stubObservers();
    const el = fakeEl();
    const changes: Array<{ following: boolean; unseen: boolean }> = [];
    const stick = attachStickToBottom(el as unknown as HTMLElement, (s) => changes.push(s));

    stick.jumpToEnd();
    expect(el.scrollTop).toBe(800);

    el.scrollHeight = 1500; grow();
    expect(el.scrollTop).toBe(1300); // still pinned

    el.fire('wheel', { deltaY: -100 });
    el.scrollTop = 1000; el.fire('scroll');
    expect(stick.following).toBe(false);

    el.scrollHeight = 2000; grow();
    expect(el.scrollTop).toBe(1000); // stays put
    expect(changes.at(-1)).toEqual({ following: false, unseen: true });

    stick.jumpToEnd(true); // no scrollTo on the fake: falls back to an instant pin
    expect(el.scrollTop).toBe(1800);
    expect(changes.at(-1)).toEqual({ following: true, unseen: false });
    stick.dispose();
  });

  it('a wheel up that a terminal inside took is not the reader leaving', () => {
    stubObservers();
    const el = fakeEl();
    const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
    el.fire('wheel', { deltaY: -100, defaultPrevented: true });
    expect(stick.following).toBe(true);
  });

  describe('a size the reader changed (watch with held)', () => {
    /** A block, the header pressed in it at 50, and where that header is drawn after the change. */
    function pressed(at: number) {
      const el = fakeEl();
      const block = {};
      const header = { isConnected: true, getBoundingClientRect: () => ({ top: at }) };
      return { el, block, header };
    }

    it('at the end, keeps what was pressed in place and stops following, whatever else grew with it', () => {
      const resized = stubObservers();
      const { el, block, header } = pressed(50);
      const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
      stick.jumpToEnd();
      let held: { element: Element; top: number } | null = { element: header as unknown as Element, top: 50 };
      stick.watch(block as Element, { held: () => held });
      el.scrollHeight = 1500; resized({}, block);
      expect(el.scrollTop).toBe(800);
      expect(stick.following).toBe(false);
      held = null;
      el.scrollHeight = 1600; resized({});
      expect(el.scrollTop).toBe(800); // a block still printing below does not take it away
    });

    it('takes back what the change moved the header by, as far as the content allows', () => {
      const resized = stubObservers();
      const { el, block, header } = pressed(-300);
      const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
      stick.restore(500);
      stick.watch(block as Element, { held: () => ({ element: header as unknown as Element, top: 50 }) });
      resized(block);
      expect(el.scrollTop).toBe(150);
      expect(stick.following).toBe(false);
    });

    it('goes on following when the end is still what they see', () => {
      const resized = stubObservers();
      const { el, block, header } = pressed(50);
      const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
      stick.jumpToEnd();
      stick.watch(block as Element, { held: () => ({ element: header as unknown as Element, top: 50 }) });
      resized(block);
      expect(stick.following).toBe(true);
    });

    it('is the end\'s when nothing was pressed, and nobody\'s once released', () => {
      const resized = stubObservers();
      const { el, block } = pressed(50);
      const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
      stick.jumpToEnd();
      const release = stick.watch(block as Element, { held: () => null });
      el.scrollHeight = 1500; resized(block);
      expect(el.scrollTop).toBe(1300);
      expect(stick.following).toBe(true);
      release();
    });

    it('without pinning (the entry at the top), moves for what was pressed only', () => {
      const resized = stubObservers();
      const { el, block, header } = pressed(-300);
      const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
      stick.jumpToEnd();
      let held: { element: Element; top: number } | null = null;
      stick.watch(block as Element, { held: () => held, pin: false });
      el.scrollHeight = 1500; resized(block);
      expect(el.scrollTop).toBe(800);
      held = { element: header as unknown as Element, top: 50 };
      resized(block);
      expect(el.scrollTop).toBe(450);
    });
  });

  it('restore keeps a scrolled-up position and does not follow', () => {
    stubObservers();
    const el = fakeEl();
    const stick = attachStickToBottom(el as unknown as HTMLElement, () => {});
    stick.restore(300);
    expect(el.scrollTop).toBe(300);
    expect(stick.following).toBe(false);
    stick.restore(790);
    expect(stick.following).toBe(true);
  });
});
