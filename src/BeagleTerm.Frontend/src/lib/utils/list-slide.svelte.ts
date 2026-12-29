import { untrack } from 'svelte';
import { cubicOut } from 'svelte/easing';

/** How long a row takes to its new place. */
const SLIDE_MS = 200;

/**
 * The slide of one keyed list, for `animate:`: rows slide when the order changes, or one comes or goes, and at no other
 * time. A row that grew a line, or a list that got a scrollbar, is laid out anew at once.
 *
 * `keys` are the list's keys in the order they are drawn. Call it while the component is set up, before its rows are.
 */
export function listSlide(keys: () => readonly string[]) {
  /** When the slide of the latest change of order is over (`performance.now()`). Plain: nothing draws it. */
  let slideUntil = 0;
  let lastOrder: string | null = null;
  const order = $derived(keys().join('\u001f'));
  // Before the rows are drawn in their new order: the slide is asked for right after.
  $effect.pre(() => {
    const now = order;
    untrack(() => {
      if (lastOrder !== null && now !== lastOrder) slideUntil = performance.now() + SLIDE_MS;
      lastOrder = now;
    });
  });

  /**
   * From where the row was to where it is, at its own size. Svelte asks this of every row whose box is not what it was,
   * each time the list is a new array, and most are one with every word a terminal says. Its own `flip` also scales
   * between the two sizes, so a line or a scrollbar that came stretched and slid every row under it.
   * `held` is the row in hand: it follows the pointer, not this.
   */
  return (_: Element, { from, to }: { from: DOMRect; to: DOMRect }, { held = false }: { held?: boolean } = {}) => {
    const still = held || (typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches);
    const [dx, dy] = [from.left - to.left, from.top - to.top];
    return {
      duration: still ? 0 : Math.max(0, slideUntil - performance.now()),
      easing: cubicOut,
      css: (_t: number, u: number) => `transform: translate(${u * dx}px, ${u * dy}px);`
    };
  };
}
