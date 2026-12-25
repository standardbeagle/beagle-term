/**
 * Whether someone is using this window: a key, a click, a touch, a wheel or the pointer moving over it in the last
 * {@link UNUSED_AFTER_MS}. A window left open on a second screen, or on a tablet on the desk, is visible all day and
 * used for an hour of it, and each of its periodic reads is work on every connected host: at the pace of a window in
 * use they were most of what an untouched one cost.
 *
 * Slower, never stopped: what is on show stays at most {@link UNUSED_POLL_MS} old for someone who only glances at it,
 * and the first touch reads at once. What the hosts push (activity, notices, questions) does not pass through here.
 */
import { pageVisibility, type VisibilitySource } from './page-visibility.svelte';

export const UNUSED_AFTER_MS = 5 * 60_000;
export const UNUSED_POLL_MS = 60_000;

/** What counts as using it. Not `focus`: a window that opens or closes over this one moves the focus with nobody there. */
const SIGNS = ['pointerdown', 'pointermove', 'keydown', 'wheel', 'touchstart'] as const;

export type UseSource = {
  inUse(): boolean;
  subscribe(listener: (used: boolean) => void): () => void;
};

export function createPageUse(
  target: EventTarget | undefined = typeof window !== 'undefined' ? window : undefined,
  visibility: VisibilitySource = pageVisibility,
) {
  // Opening it is using it.
  let lastSign = Date.now();
  let used = true;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let started = false;
  const listeners = new Set<(used: boolean) => void>();

  function set(value: boolean) {
    if (used === value) return;
    used = value;
    for (const listener of [...listeners]) {
      try { listener(value); } catch (err) { console.error('[page-use] listener failed', err); }
    }
  }

  // One timer for the whole wait, set again only when it ends: the signs come with every move of the pointer.
  function watch(ms: number) {
    timer = setTimeout(() => {
      timer = undefined;
      const left = lastSign + UNUSED_AFTER_MS - Date.now();
      if (left > 0) watch(left);
      else set(false);
    }, ms);
  }

  function sign() {
    lastSign = Date.now();
    if (timer === undefined) watch(UNUSED_AFTER_MS);
    set(true);
  }

  // Bringing the window up is using it. Followed from here, before any reader follows the page's visibility, so that
  // they find it in use when they hear that it can be seen.
  visibility.subscribe((visible) => { if (visible && started) sign(); });

  return {
    inUse: () => used,
    /** Called with the new value on every change. Returns an unsubscribe. */
    subscribe(listener: (used: boolean) => void): () => void {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    /** Starts following the window's input. Until then it counts as in use. Returns a stop. Idempotent. */
    start(): () => void {
      if (!started && target) {
        started = true;
        for (const type of SIGNS) target.addEventListener(type, sign, { capture: true, passive: true });
        sign();
      }
      return () => {
        if (!started || !target) return;
        started = false;
        for (const type of SIGNS) target.removeEventListener(type, sign, { capture: true });
        clearTimeout(timer);
        timer = undefined;
      };
    },
  };
}

export const pageUse = createPageUse();

/**
 * {@link whileVisible} for a read whose answer is only looked at: every `ms` while the window is in use, every
 * `unusedMs` while it is on show and nobody touches it, not at all while it cannot be seen, and once on coming back
 * from either. Returns a stop.
 */
export function whileInUse(
  tick: () => void,
  ms: number,
  { unusedMs = UNUSED_POLL_MS, visibility = pageVisibility, use = pageUse }: { unusedMs?: number; visibility?: VisibilitySource; use?: UseSource } = {},
): () => void {
  let timer: ReturnType<typeof setInterval> | undefined;
  let visible = visibility.isVisible();
  let used = use.inUse();
  const arm = () => {
    clearInterval(timer);
    timer = visible ? setInterval(tick, used ? ms : Math.max(ms, unusedMs)) : undefined;
  };
  // One reader of both: a window brought up changes both at once, and that is one read.
  const changed = () => {
    const was = { visible, used };
    visible = visibility.isVisible();
    used = use.inUse();
    if (visible === was.visible && used === was.used) return;
    arm();
    if (visible && (!was.visible || (used && !was.used))) tick();
  };
  const unsubscribes = [visibility.subscribe(changed), use.subscribe(changed)];
  arm();
  return () => {
    for (const unsubscribe of unsubscribes) unsubscribe();
    clearInterval(timer);
    timer = undefined;
  };
}
