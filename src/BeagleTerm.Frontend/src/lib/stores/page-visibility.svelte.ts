/**
 * Whether anyone can see this page: false while the document is hidden, the native window is
 * minimized OR the screen is locked.
 *
 * All three, because none is enough alone. `document.hidden` covers a browser tab in dev mode, but
 * WebView2 does not set it when the window hosting it is minimized — only the host can, through the
 * controller's visibility, and Photino does not expose that. So the host reports its own minimize
 * and restore (`window:state`, sent by AppHost; wired in main.ts) and this store combines them.
 * Behind the lock screen a window counts as shown for Windows and WebView2 alike, so the host
 * reports that as well (Windows; docs/states/window-seen.md).
 *
 * Periodic work that only exists to be looked at reads this and stops while nobody can look:
 * the activity clock (elapsed times, "gone quiet"), the docked-terminal preview poll (a screenful
 * per docked terminal every 2s, carried through the GUI's message pump and the window's UI thread),
 * and CSS animations (`:root[data-dormant]` in global.css pauses them). State that DECIDES
 * something — attention, activity state — keeps its own inputs and is re-read the moment the page
 * is visible again.
 *
 * No imports beyond svelte, so the stores that read it stay cheap to unit-test.
 */
import { flushSync } from 'svelte';

export type VisibilitySource = {
  isVisible(): boolean;
  subscribe(listener: (visible: boolean) => void): () => void;
};

/** `window:state`: each message names only what changed. */
export type HostWindowState = { minimized?: boolean; locked?: boolean };

/** What only someone in front of an unlocked screen can do. Not `pointermove`: Chromium makes those up when the layout moves. */
const TOUCHES = ['pointerdown', 'keydown', 'wheel', 'touchstart'] as const;

export function createPageVisibility(doc: Document | undefined = typeof document !== 'undefined' ? document : undefined) {
  let documentHidden = $state(doc?.hidden === true);
  let minimized = $state(false);
  let locked = $state(false);
  const listeners = new Set<(visible: boolean) => void>();
  let last = doc?.hidden !== true;
  let started = false;

  const compute = () => !documentHidden && !minimized && !locked;

  function applyDormant(visible: boolean) {
    if (!doc) return;
    if (visible) doc.documentElement.removeAttribute('data-dormant');
    else doc.documentElement.setAttribute('data-dormant', '');
  }

  function changed() {
    const now = compute();
    if (now === last) return;
    last = now;
    applyDormant(now);
    for (const listener of [...listeners]) {
      try { listener(now); } catch (err) { console.error('[page-visibility] listener failed', err); }
    }
  }

  return {
    /** Reactive. */
    get visible() {
      return compute();
    },
    isVisible(): boolean {
      return compute();
    },
    /** Out of sight only because the screen is locked: what is on show now is what the unlock shows. */
    onlyLocked(): boolean {
      return locked && !minimized && !documentHidden;
    },
    /** Called with the new value on every change. Returns an unsubscribe. For plain modules. */
    subscribe(listener: (visible: boolean) => void): () => void {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    /** The host's report (`window:state`). */
    setMinimized(value: boolean) {
      minimized = value;
      flushSync();
      changed();
    },
    /** The host's report of the lock screen (`window:state`). */
    setLocked(value: boolean) {
      if (locked === value) return;
      locked = value;
      flushSync();
      changed();
    },
    hostSays(state: HostWindowState | undefined) {
      if (typeof state?.minimized === 'boolean') this.setMinimized(state.minimized);
      if (typeof state?.locked === 'boolean') this.setLocked(state.locked);
    },
    /** Starts following `document.visibilitychange`. Idempotent. */
    start() {
      if (started || !doc) return;
      started = true;
      applyDormant(compute());
      doc.addEventListener('visibilitychange', () => {
        documentHidden = doc.hidden === true;
        flushSync();
        changed();
      });
      // An unlock the host was not told of must not leave a page that draws nothing in front of someone.
      for (const type of TOUCHES) {
        doc.addEventListener(type, () => { if (locked) this.setLocked(false); }, { capture: true, passive: true });
      }
    }
  };
}

export const pageVisibility = createPageVisibility();

/**
 * Runs `tick` every `ms` while the page can be seen, and once on becoming visible. While it cannot (the document
 * hidden, the window minimized or the screen locked) there is no timer at all, so a minimized window wakes nobody up: a poll that only
 * checked `document.visibilityState` in its callback kept firing while minimized, because WebView2 leaves the
 * document "visible" then. Returns a stop.
 */
export function whileVisible(tick: () => void, ms: number, source: VisibilitySource = pageVisibility): () => void {
  let timer: ReturnType<typeof setInterval> | undefined;
  const arm = (visible: boolean) => {
    if (visible && timer === undefined) timer = setInterval(tick, ms);
    else if (!visible && timer !== undefined) { clearInterval(timer); timer = undefined; }
  };
  const unsubscribe = source.subscribe((visible) => {
    arm(visible);
    if (visible) tick();
  });
  arm(source.isVisible());
  return () => {
    unsubscribe();
    if (timer !== undefined) clearInterval(timer);
    timer = undefined;
  };
}
