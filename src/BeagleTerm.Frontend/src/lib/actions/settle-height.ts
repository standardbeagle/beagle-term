/**
 * A card whose details arrive in pieces (a rail row's place, a holder line) must not jump once per piece.
 *
 * `use:settleHeight` goes on a box whose ONE child holds the content. When the child's height changes, the box
 * keeps the height it shows for `delay` ms — further changes in that window only move the target — and then
 * moves to the final height once, in `duration` ms, ease-out. So three fields landing 40ms apart are one
 * movement, a change undone inside the window is none, and the list below never steps.
 *
 * - The first measurement is taken as is: a card paints at its own height, never grows from nothing.
 * - A change of WIDTH (the rail resized) is followed at once: that is the user's drag, not late data.
 * - `prefers-reduced-motion: reduce` follows every change at once (the skeletons are what keep it still).
 *
 * The box clips only while it holds or moves (`overflow: hidden` inline), so a focus ring is never cut at rest.
 */
export const SETTLE_DELAY_MS = 120;
export const SETTLE_DURATION_MS = 180;
const EASE_OUT = 'cubic-bezier(0.2, 0.8, 0.2, 1)';

export interface SettleHeightOptions {
  delay?: number;
  duration?: number;
  /** Test seam; defaults to the `prefers-reduced-motion` media query. */
  reduceMotion?: () => boolean;
}

function prefersReducedMotion(): boolean {
  return typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
}

/**
 * The scheduling, apart from the DOM so it can be tested: `measure(h, w)` for each size the content takes,
 * `show(h | null)` is called with the height the box must show (null = its own, natural height) and whether
 * that change animates.
 */
export function createHeightSettler(
  show: (height: number | null, animate: boolean) => void,
  opts: SettleHeightOptions = {}
) {
  const delay = opts.delay ?? SETTLE_DELAY_MS;
  const reduce = opts.reduceMotion ?? prefersReducedMotion;
  let shown: number | null = null;   // what the box displays (natural until the first change)
  let width: number | null = null;
  let target = 0;
  let timer: ReturnType<typeof setTimeout> | null = null;
  let moving = false;

  function release() {
    if (timer) clearTimeout(timer);
    timer = null;
    moving = false;
    show(null, false);
  }

  return {
    measure(height: number, w: number) {
      const widthChanged = width !== null && Math.abs(w - width) > 0.5;
      width = w;
      if (shown === null || widthChanged || reduce()) {
        // First paint, a resize, or no motion wanted: the box is its content's height, now.
        const wasHeld = timer !== null || moving;
        shown = height;
        target = height;
        if (wasHeld) release();
        return;
      }
      target = height;
      if (moving) {
        // Already on its way: retarget the running transition instead of starting a second one.
        shown = height;
        show(height, true);
        return;
      }
      if (timer) return;                       // inside the window: only the target moves
      if (Math.abs(height - shown) < 0.5) return;
      show(shown, false);                      // hold where it is
      timer = setTimeout(() => {
        timer = null;
        if (Math.abs(target - (shown ?? target)) < 0.5) { release(); return; }
        moving = true;
        shown = target;
        show(target, true);
      }, delay);
    },
    /** The move finished: the box returns to its natural height (which is now the same). */
    settled() {
      if (moving && timer === null) release();
    },
    destroy() {
      if (timer) clearTimeout(timer);
      timer = null;
    }
  };
}

export function settleHeight(box: HTMLElement, opts: SettleHeightOptions = {}) {
  const duration = opts.duration ?? SETTLE_DURATION_MS;
  let fallback: ReturnType<typeof setTimeout> | null = null;
  const settler = createHeightSettler((height, animate) => {
    if (fallback) { clearTimeout(fallback); fallback = null; }
    if (height === null) {
      box.style.transition = '';
      box.style.height = '';
      box.style.overflow = '';
      return;
    }
    box.style.overflow = 'hidden';
    box.style.transition = animate ? `height ${duration}ms ${EASE_OUT}` : '';
    box.style.height = `${height}px`;
    // transitionend is not promised (a hidden tab, an unchanged value): never stay pinned.
    if (animate) fallback = setTimeout(() => settler.settled(), duration + 60);
  }, opts);

  const onEnd = (e: TransitionEvent) => {
    if (e.target === box && e.propertyName === 'height') settler.settled();
  };
  box.addEventListener('transitionend', onEnd);

  const content = box.firstElementChild as HTMLElement | null;
  const observer = typeof ResizeObserver === 'function' && content
    ? new ResizeObserver((entries) => {
        const box2 = entries[entries.length - 1]?.borderBoxSize?.[0];
        const rect = content.getBoundingClientRect();
        settler.measure(box2 ? box2.blockSize : rect.height, box2 ? box2.inlineSize : rect.width);
      })
    : null;
  if (observer && content) observer.observe(content);

  return {
    destroy() {
      observer?.disconnect();
      box.removeEventListener('transitionend', onEnd);
      if (fallback) clearTimeout(fallback);
      settler.destroy();
    }
  };
}
