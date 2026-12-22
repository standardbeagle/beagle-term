/**
 * Whether somebody is at this window: it is visible, and there has been a key, a click or a move of the pointer in the
 * last minute. A window left open on a desk is visible all night; that is not being seen.
 */
import { pageVisibility } from './page-visibility.svelte';

export const PRESENT_MS = 60_000;

function createUserPresent() {
  let active = $state(false);
  let timer: ReturnType<typeof setTimeout> | null = null;
  let last = 0;

  function touched(): void {
    const now = Date.now();
    // A pointer moves hundreds of times a second: once a second is enough to know.
    if (active && now - last < 1000) return;
    last = now;
    active = true;
    if (timer) clearTimeout(timer);
    timer = setTimeout(() => { active = false; }, PRESENT_MS);
  }

  return {
    get present(): boolean {
      return active && pageVisibility.visible;
    },
    /** Listens on the window while something asks. Returns the release. */
    start(): () => void {
      const events = ['pointermove', 'pointerdown', 'keydown', 'wheel'] as const;
      for (const e of events) window.addEventListener(e, touched, { capture: true, passive: true });
      return () => {
        for (const e of events) window.removeEventListener(e, touched, { capture: true });
        if (timer) clearTimeout(timer);
        timer = null;
        active = false;
      };
    }
  };
}

export const userPresent = createUserPresent();
