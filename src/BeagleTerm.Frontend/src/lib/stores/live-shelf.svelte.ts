/**
 * Which execution blocks are in view, for the live shelf (utils/live-shelf.ts).
 *
 * One IntersectionObserver for the page, rooted at the viewport: an ancestor's `overflow` still
 * clips, so a block scrolled out of its pane reads as not intersecting. The answers live here, keyed
 * by execution id — never on the element (no-dom-state). An id is forgotten when its last element
 * stops being observed, so the map is bounded by what is mounted.
 *
 * A block with NO BOX — its desktop hidden with `display: none`, or its slot parked — also reads as
 * not intersecting, and that is not "scrolled away": it is "not laid out", which says nothing either
 * way. Such an entry makes the id unknown (deleted), never `false`; otherwise every background
 * desktop's shelf would list all of its live blocks, poll their previews and hold the clock, and a
 * revealed desktop would flash stubs for blocks that are on screen. An observer only reports a
 * CHANGE, so a block that had no box and is still out of view when it gets one would never be
 * reported again: `rescan()` (on reveal) and the action's `parked` flip re-observe, which makes the
 * observer report the current state afresh.
 *
 * `observeVisibility` is the Svelte action that does the wiring. It goes on a block's `.exec-slot`,
 * which is `display: contents` (no box of its own), so it observes the slot's first child — the
 * `.execution-block` itself.
 */
import { flushSync } from 'svelte';

type ObserverFactory = (callback: IntersectionObserverCallback) => IntersectionObserver | null;

/** No layout box: `display: none` on the element or an ancestor. */
function hasNoBox(entry: IntersectionObserverEntry): boolean {
  const r = entry.boundingClientRect;
  return !!r && r.width === 0 && r.height === 0;
}

const defaultFactory: ObserverFactory = (callback) =>
  typeof IntersectionObserver === 'undefined' ? null : new IntersectionObserver(callback, { threshold: 0 });

export function createLiveShelfVisibility(factory: ObserverFactory = defaultFactory) {
  /** id → intersecting. Absent = not reported yet, which counts as visible. */
  let visible = $state<Record<string, boolean>>({});
  let observer: IntersectionObserver | null = null;
  const idOf = new Map<Element, string>();

  function onEntries(entries: IntersectionObserverEntry[]) {
    let next: Record<string, boolean> | null = null;
    for (const entry of entries) {
      const id = idOf.get(entry.target);
      if (!id) continue;
      if (hasNoBox(entry)) {
        if (!(id in (next ?? visible))) continue;
        next ??= { ...visible };
        delete next[id];
        continue;
      }
      const now = entry.isIntersecting;
      if ((next ?? visible)[id] === now) continue;
      next ??= { ...visible };
      next[id] = now;
    }
    if (!next) return;
    visible = next;
    flushSync();
  }

  /** Re-observe `el`: the observer then reports its current state, whatever it last reported. */
  function reobserve(el: Element) {
    if (!observer || !idOf.has(el)) return;
    const id = idOf.get(el)!;
    if (id in visible) {
      const { [id]: _stale, ...rest } = visible;
      visible = rest;
    }
    observer.unobserve(el);
    observer.observe(el);
  }

  function forget(id: string) {
    for (const other of idOf.values()) if (other === id) return;
    if (!(id in visible)) return;
    const { [id]: _gone, ...rest } = visible;
    visible = rest;
  }

  /** Watch `el` as the block `id`. Returns the release; the observer goes when nothing is watched. */
  function observe(el: Element, id: string): () => void {
    observer ??= factory(onEntries);
    if (!observer) return () => {};
    idOf.set(el, id);
    observer.observe(el);
    let released = false;
    return () => {
      if (released) return;
      released = true;
      observer?.unobserve(el);
      idOf.delete(el);
      forget(id);
      if (idOf.size === 0) {
        observer?.disconnect();
        observer = null;
      }
    };
  }

  return {
    /** True only once the observer has reported the block out of view. */
    isHidden(id: string): boolean {
      return visible[id] === false;
    },
    observe,
    reobserve,
    /**
     * Forget every answer and ask again — for a desktop or terminal layer just revealed. What was
     * recorded while it was hidden is stale, and an unchanged "out of view" would not be re-reported.
     */
    rescan() {
      if (!observer) return;
      visible = {};
      for (const el of idOf.keys()) {
        observer.unobserve(el);
        observer.observe(el);
      }
    },
    /** Test seam. */
    get size() { return idOf.size; }
  };
}

export const liveShelfVisibility = createLiveShelfVisibility();

export interface ObservedSlot {
  id: string;
  /** A parked slot is `display: none`; unparking it re-observes (see the module comment). */
  parked: boolean;
}

/**
 * `use:observeVisibility={{ id, parked }}` on an `.exec-slot`. Observes the slot's first element
 * child (the slot itself is `display: contents`); cleans up on destroy, re-targets on an id change
 * (a queued block is renamed when it starts) and re-observes when the slot is unparked.
 */
export function observeVisibility(node: HTMLElement, slot: ObservedSlot) {
  const target = () => node.firstElementChild ?? node;
  let current = slot;
  let el = target();
  let release = liveShelfVisibility.observe(el, current.id);
  return {
    update(next: ObservedSlot) {
      const prev = current;
      current = next;
      if (next.id !== prev.id || target() !== el) {
        release();
        el = target();
        release = liveShelfVisibility.observe(el, next.id);
      } else if (prev.parked && !next.parked) {
        liveShelfVisibility.reobserve(el);
      }
    },
    destroy() {
      release();
    }
  };
}
