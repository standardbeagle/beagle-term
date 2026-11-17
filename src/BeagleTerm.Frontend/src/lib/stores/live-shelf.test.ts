import { describe, it, expect, beforeEach, vi } from 'vitest';
import { createLiveShelfVisibility } from './live-shelf.svelte';

/** A stand-in IntersectionObserver the test drives by hand. */
class FakeObserver {
  observed = new Set<Element>();
  disconnected = false;
  constructor(readonly callback: IntersectionObserverCallback) {}
  observe(el: Element) { this.observed.add(el); }
  unobserve(el: Element) { this.observed.delete(el); }
  disconnect() { this.disconnected = true; this.observed.clear(); }
  report(el: Element, isIntersecting: boolean, box = { width: 100, height: 40 }) {
    this.callback(
      [{ target: el, isIntersecting, boundingClientRect: box } as unknown as IntersectionObserverEntry],
      this as unknown as IntersectionObserver
    );
  }
  /** What a `display: none` element (or a parked slot's block) reports: no box at all. */
  reportNoBox(el: Element) {
    this.report(el, false, { width: 0, height: 0 });
  }
}

let observers: FakeObserver[] = [];
const factory = (cb: IntersectionObserverCallback) => {
  const o = new FakeObserver(cb);
  observers.push(o);
  return o as unknown as IntersectionObserver;
};

const el = () => ({}) as Element;

beforeEach(() => { observers = []; });

describe('liveShelfVisibility', () => {
  it('counts a block as visible until the observer says otherwise', () => {
    const v = createLiveShelfVisibility(factory);
    const a = el();
    v.observe(a, 'a');
    expect(v.isHidden('a')).toBe(false);
    observers[0].report(a, false);
    expect(v.isHidden('a')).toBe(true);
    observers[0].report(a, true);
    expect(v.isHidden('a')).toBe(false);
  });

  it('shares one observer, and disconnects it when the last block is released', () => {
    const v = createLiveShelfVisibility(factory);
    const a = el();
    const b = el();
    const ra = v.observe(a, 'a');
    const rb = v.observe(b, 'b');
    expect(observers).toHaveLength(1);
    expect(observers[0].observed.size).toBe(2);
    ra();
    expect(observers[0].disconnected).toBe(false);
    rb();
    expect(observers[0].disconnected).toBe(true);
    expect(v.size).toBe(0);
    // A later block gets a fresh observer.
    v.observe(el(), 'c');
    expect(observers).toHaveLength(2);
  });

  it('forgets a released block, so the map is bounded by what is mounted', () => {
    const v = createLiveShelfVisibility(factory);
    const a = el();
    const release = v.observe(a, 'a');
    observers[0].report(a, false);
    release();
    expect(v.isHidden('a')).toBe(false);
    // A report that arrives after release is ignored.
    observers[0].report(a, false);
    expect(v.isHidden('a')).toBe(false);
  });

  it('release is idempotent', () => {
    const v = createLiveShelfVisibility(factory);
    const release = v.observe(el(), 'a');
    const keep = v.observe(el(), 'b');
    release();
    release();
    expect(v.size).toBe(1);
    keep();
  });

  it('treats a block with no box (a display:none desktop) as unknown, never as out of view', () => {
    const v = createLiveShelfVisibility(factory);
    const onScreen = el();
    const scrolledAway = el();
    v.observe(onScreen, 'a');
    v.observe(scrolledAway, 'b');
    observers[0].report(onScreen, true);
    observers[0].report(scrolledAway, false);
    expect(v.isHidden('b')).toBe(true);
    // The desktop is hidden: both lose their box. Neither may read as "scrolled away".
    observers[0].reportNoBox(onScreen);
    observers[0].reportNoBox(scrolledAway);
    expect(v.isHidden('a')).toBe(false);
    expect(v.isHidden('b')).toBe(false);
  });

  it('rescan forgets what was recorded and re-observes, so an unchanged state is reported again', () => {
    const v = createLiveShelfVisibility(factory);
    const a = el();
    v.observe(a, 'a');
    observers[0].report(a, false);
    const observeSpy = vi.spyOn(observers[0], 'observe');
    v.rescan();
    // Nothing shows before the observer answers (no flash of stale stubs on reveal)...
    expect(v.isHidden('a')).toBe(false);
    expect(observeSpy).toHaveBeenCalledWith(a);
    // ...and its fresh answer lands.
    observers[0].report(a, false);
    expect(v.isHidden('a')).toBe(true);
  });

  it('reobserve forgets one block and asks again (an unparked slot)', () => {
    const v = createLiveShelfVisibility(factory);
    const a = el();
    const b = el();
    v.observe(a, 'a');
    v.observe(b, 'b');
    observers[0].report(a, false);
    observers[0].report(b, false);
    v.reobserve(a);
    expect(v.isHidden('a')).toBe(false);
    expect(v.isHidden('b')).toBe(true);
  });

  it('does nothing where IntersectionObserver is unavailable', () => {
    const v = createLiveShelfVisibility(() => null);
    const release = v.observe(el(), 'a');
    expect(v.isHidden('a')).toBe(false);
    expect(() => release()).not.toThrow();
  });
});
