/**
 * When a hover card opens and closes, without flicker: it opens only after the pointer (or keyboard
 * focus) has rested on its anchor for `showDelay`, and closes only after it has been away from BOTH
 * the anchor and the card for `hideDelay` — so moving from the anchor onto the card, across the gap
 * between them, keeps it open. `cancel()` closes at once (a press, a drag, Escape).
 *
 * Each source (`anchor`, `card`, `focus`) is tracked separately: the card stays open while any of
 * them is engaged. Timers are injectable for tests.
 */
export type HoverSource = 'anchor' | 'card' | 'focus';

export interface HoverIntentOptions {
  showDelay?: number;
  hideDelay?: number;
  onChange: (open: boolean) => void;
  setTimer?: (fn: () => void, ms: number) => unknown;
  clearTimer?: (handle: unknown) => void;
}

export interface HoverIntent {
  enter(source: HoverSource): void;
  leave(source: HoverSource): void;
  /** Closes now and forgets every engaged source, until the next `enter`. */
  cancel(): void;
  readonly open: boolean;
  dispose(): void;
}

export const HOVER_SHOW_DELAY_MS = 450;
export const HOVER_HIDE_DELAY_MS = 160;

export function createHoverIntent(opts: HoverIntentOptions): HoverIntent {
  const showDelay = opts.showDelay ?? HOVER_SHOW_DELAY_MS;
  const hideDelay = opts.hideDelay ?? HOVER_HIDE_DELAY_MS;
  const setTimer = opts.setTimer ?? ((fn, ms) => setTimeout(fn, ms));
  const clearTimer = opts.clearTimer ?? ((h) => clearTimeout(h as ReturnType<typeof setTimeout>));
  const engaged = new Set<HoverSource>();
  let open = false;
  let timer: unknown = null;

  function clear() {
    if (timer !== null) clearTimer(timer);
    timer = null;
  }

  function set(next: boolean) {
    if (open === next) return;
    open = next;
    opts.onChange(next);
  }

  return {
    enter(source) {
      engaged.add(source);
      clear();
      // The card itself can only be entered once open; entering it just keeps it so.
      if (open || source === 'card') return;
      timer = setTimer(() => {
        timer = null;
        if (engaged.size > 0) set(true);
      }, showDelay);
    },
    leave(source) {
      engaged.delete(source);
      if (engaged.size > 0) return;
      clear();
      if (!open) return;
      timer = setTimer(() => {
        timer = null;
        if (engaged.size === 0) set(false);
      }, hideDelay);
    },
    cancel() {
      engaged.clear();
      clear();
      set(false);
    },
    get open() {
      return open;
    },
    dispose() {
      engaged.clear();
      clear();
    }
  };
}
