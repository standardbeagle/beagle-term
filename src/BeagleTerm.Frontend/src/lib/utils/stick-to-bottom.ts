/**
 * Stick-to-bottom for a scrolling transcript (the agent chats' `.messages`, a terminal pane's blocks).
 *
 * While the reader is at the end, every change to the content keeps them there — a streamed chunk
 * growing the last message, a new row, a fold opening or closing, an image or markdown laying out
 * late, a replay on reattach. Scrolling up stops that; scrolling back to the end, or asking for it
 * (`jumpToEnd`), resumes it.
 *
 * The decision is pure (`onScroll` / `onContentResize`) so it can be tested without a layout engine;
 * `attachStickToBottom` is the DOM glue. It watches SIZES (ResizeObserver on the container and on each
 * direct child, MutationObserver only to observe new children), never "a message arrived": most of
 * what moves the end of a chat is not a message.
 */

/** How close to the end still counts as "at the end", in CSS pixels. */
export const STICK_THRESHOLD_PX = 40;

export interface ScrollMetrics {
  scrollTop: number;
  scrollHeight: number;
  clientHeight: number;
}

export interface StickState {
  /** Content changes keep the view pinned to the end. */
  following: boolean;
  /** Content grew while the reader was scrolled up. */
  unseen: boolean;
  /** The scrollTop of the last scroll seen, to tell a scroll up from a clamp or a pin. */
  lastScrollTop: number;
  /** The scrollHeight last seen, to tell growth from a reflow that changed nothing. */
  lastScrollHeight: number;
}

export function initialStickState(): StickState {
  return { following: true, unseen: false, lastScrollTop: 0, lastScrollHeight: 0 };
}

export function distanceFromBottom(m: ScrollMetrics): number {
  return m.scrollHeight - m.clientHeight - m.scrollTop;
}

export function isNearBottom(m: ScrollMetrics, threshold = STICK_THRESHOLD_PX): boolean {
  return distanceFromBottom(m) <= threshold;
}

/**
 * A scroll happened. Reaching the end resumes following. Leaving it stops following only when the
 * view moved UP: content growing under a pinned view, or the browser clamping scrollTop as content
 * shrinks, must never read as the reader leaving.
 */
export function onScroll(state: StickState, m: ScrollMetrics): StickState {
  const movedUp = m.scrollTop < state.lastScrollTop;
  let following = state.following;
  // Near the end but still moving up is the first step of a scroll away (a smooth wheel scroll starts
  // with a few px): it must not undo `onUserScrollUp`, or the next pin takes the reader back down.
  // Exactly at the end is the browser's clamp after the content shrank.
  if (isNearBottom(m)) following = state.following || !movedUp || distanceFromBottom(m) <= 1;
  // A small move up with the content resized since it was last seen is the browser's: the content shrank
  // (a "Waiting…" line went) and grew again before this event was delivered, so it reads as a step away.
  else if (movedUp && (m.scrollHeight === state.lastScrollHeight || state.lastScrollTop - m.scrollTop > STICK_THRESHOLD_PX))
    following = false;
  return {
    following,
    unseen: following ? false : state.unseen,
    lastScrollTop: m.scrollTop,
    lastScrollHeight: state.lastScrollHeight,
  };
}

/** The reader asked to go up (a wheel or swipe up): stop following before any pin can land. */
export function onUserScrollUp(state: StickState, m: ScrollMetrics): StickState {
  if (m.scrollHeight <= m.clientHeight) return state; // nothing to scroll
  return { ...state, following: false };
}

/** The content or the viewport changed size. `pin` says whether to move to the end now. */
export function onContentResize(state: StickState, m: ScrollMetrics): { state: StickState; pin: boolean } {
  const grew = m.scrollHeight > state.lastScrollHeight;
  if (state.following) {
    return { state: { ...state, lastScrollHeight: m.scrollHeight }, pin: true };
  }
  return {
    state: { ...state, unseen: state.unseen || grew, lastScrollHeight: m.scrollHeight },
    pin: false,
  };
}

/**
 * The reader opened or folded something and the view was kept on what they pressed: they are where they put
 * themselves, so following goes on only if that is the end.
 */
export function onReaderHeld(state: StickState, m: ScrollMetrics): StickState {
  return {
    following: distanceFromBottom(m) <= 1,
    unseen: state.unseen,
    lastScrollTop: m.scrollTop,
    lastScrollHeight: m.scrollHeight,
  };
}

/** Resume following from wherever the view is (the button, a sent prompt, opening the chat). */
export function onJumpToEnd(state: StickState, m: ScrollMetrics): StickState {
  return { following: true, unseen: false, lastScrollTop: state.lastScrollTop, lastScrollHeight: m.scrollHeight };
}

export interface StickToBottom {
  readonly following: boolean;
  /** Pin to the end and follow again. `smooth` is ignored when the user prefers reduced motion. */
  jumpToEnd(smooth?: boolean): void;
  /** Restore a saved position (a remount); follows only if that position is at the end. */
  restore(scrollTop: number): void;
  /**
   * Keep pinned through this element's size changes too (not with `pin: false`). `held` is asked at each of them:
   * what the reader pressed to cause it, when the view belongs on that instead of on the end. Returns the release.
   */
  watch(target: Element, options?: { held?: () => Held | null; pin?: boolean }): () => void;
  dispose(): void;
}

/** What the reader pressed, and where it was on the screen before the size changed. */
export interface Held {
  element: Element;
  top: number;
}

export interface StickOptions {
  /**
   * Watch every direct child's size (default). False when the caller names what to watch with
   * `watch` — a child with no box of its own (`display: contents`), or one whose growth is the
   * reader's doing (opening a fold) and must not move the view.
   */
  watchChildren?: boolean;
}

/**
 * Whether a wheel or swipe up from `target` scrolls something inside `el` rather than `el` itself: a
 * scrollable table, say. (A terminal that takes the event calls preventDefault, checked apart.)
 */
function scrollsInside(target: EventTarget | null, el: HTMLElement): boolean {
  if (typeof Element === 'undefined' || !(target instanceof Element)) return false;
  for (let n: Element | null = target; n && n !== el; n = n.parentElement) {
    if (n.scrollTop > 0 && /auto|scroll/.test(getComputedStyle(n).overflowY)) return true;
  }
  return false;
}

function prefersReducedMotion(): boolean {
  return typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
}

/**
 * Keep `el` pinned to its end while the reader is there. `onChange` hears every change to
 * `following` / `unseen` (to show the jump button). Returns the controller; `dispose` disconnects.
 */
export function attachStickToBottom(
  el: HTMLElement,
  onChange: (s: { following: boolean; unseen: boolean }) => void,
  { watchChildren = true }: StickOptions = {},
): StickToBottom {
  let state = initialStickState();
  const metrics = (): ScrollMetrics => ({
    scrollTop: el.scrollTop,
    scrollHeight: el.scrollHeight,
    clientHeight: el.clientHeight,
  });
  let reported = { following: state.following, unseen: state.unseen };
  const report = () => {
    if (reported.following === state.following && reported.unseen === state.unseen) return;
    reported = { following: state.following, unseen: state.unseen };
    onChange(reported);
  };
  const pin = () => {
    el.scrollTop = el.scrollHeight;
    state = { ...state, lastScrollTop: el.scrollTop };
  };

  const watched = new Map<Element, { held?: () => Held | null; pin?: boolean }>();
  const sizesChanged = (entries: readonly ResizeObserverEntry[] = []) => {
    for (const { target } of entries) {
      const held = watched.get(target)?.held?.();
      if (!held) continue;
      // Even at the end, and whatever else grew in the same frame: what someone just opened stays in view. The
      // browser's scroll anchoring has already run and may have kept something below it in place instead.
      if (held.element.isConnected) el.scrollTop += held.element.getBoundingClientRect().top - held.top;
      state = onReaderHeld(state, metrics());
      report();
      return;
    }
    if (entries.length === 0 || entries.some(({ target }) => watched.get(target)?.pin !== false)) contentChanged();
  };

  const contentChanged = () => {
    const r = onContentResize(state, metrics());
    state = r.state;
    if (r.pin) pin();
    report();
  };

  const handleScroll = () => {
    state = onScroll(state, metrics());
    report();
  };
  const handleWheel = (e: WheelEvent) => {
    if (e.deltaY >= 0 || e.defaultPrevented || scrollsInside(e.target, el)) return;
    state = onUserScrollUp(state, metrics());
    report();
  };
  let touchY: number | null = null;
  const handleTouchStart = (e: TouchEvent) => { touchY = e.touches[0]?.clientY ?? null; };
  const handleTouchMove = (e: TouchEvent) => {
    const y = e.touches[0]?.clientY;
    if (touchY !== null && y !== undefined && y > touchY && !e.defaultPrevented && !scrollsInside(e.target, el)) {
      state = onUserScrollUp(state, metrics());
      report();
    }
    touchY = y ?? touchY;
  };

  el.addEventListener('scroll', handleScroll, { passive: true });
  el.addEventListener('wheel', handleWheel, { passive: true });
  el.addEventListener('touchstart', handleTouchStart, { passive: true });
  el.addEventListener('touchmove', handleTouchMove, { passive: true });

  // Sizes, not messages: the container (a permission card or plan below it shrinks the viewport)
  // and each direct child (streamed text, a fold opening, an image decoding).
  const resize = typeof ResizeObserver === 'function' ? new ResizeObserver(sizesChanged) : null;
  if (resize) {
    resize.observe(el);
    if (watchChildren) for (const child of Array.from(el.children)) resize.observe(child);
  }
  const mutation = typeof MutationObserver === 'function'
    ? new MutationObserver((records) => {
        if (watchChildren) for (const r of records) {
          r.addedNodes.forEach((n) => { if (n instanceof Element) resize?.observe(n); });
          r.removedNodes.forEach((n) => { if (n instanceof Element) resize?.unobserve(n); });
        }
        contentChanged();
      })
    : null;
  mutation?.observe(el, { childList: true });

  return {
    get following() { return state.following; },
    jumpToEnd(smooth = false) {
      state = onJumpToEnd(state, metrics());
      if (smooth && !prefersReducedMotion() && typeof el.scrollTo === 'function') {
        // A smooth scroll only moves DOWN, which onScroll never reads as leaving; a pin landing
        // mid-way just finishes it.
        el.scrollTo({ top: el.scrollHeight, behavior: 'smooth' });
      } else {
        pin();
      }
      report();
    },
    restore(scrollTop: number) {
      el.scrollTop = scrollTop;
      const m = metrics();
      state = { ...state, following: isNearBottom(m), unseen: false, lastScrollTop: m.scrollTop, lastScrollHeight: m.scrollHeight };
      report();
    },
    watch(target: Element, options = {}) {
      watched.set(target, options);
      resize?.observe(target);
      return () => { watched.delete(target); resize?.unobserve(target); };
    },
    dispose() {
      resize?.disconnect();
      mutation?.disconnect();
      el.removeEventListener('scroll', handleScroll);
      el.removeEventListener('wheel', handleWheel);
      el.removeEventListener('touchstart', handleTouchStart);
      el.removeEventListener('touchmove', handleTouchMove);
    },
  };
}
