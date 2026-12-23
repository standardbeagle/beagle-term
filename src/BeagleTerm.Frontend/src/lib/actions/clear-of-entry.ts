import { placeToasts } from '$lib/utils/toast-placement';

/** The places the user types in: a terminal's command bar, a chat's entry. */
const ENTRY_BARS = '.command-input, .input-area';

/**
 * Keeps the notifications in the corner clear of the entry bars (`placeToasts` has the rule), by setting
 * `--toast-bottom` and `--toast-max-height` on the stack.
 *
 * Nothing here runs on a timer: a notification that waits for the user can be open for hours. It measures when the
 * stack, a bar or the pane around one changes size (a split, a dragged divider, a question in the bar, another
 * desktop), when the window does, and when the focus moves (a chat that opens over a pane takes it).
 */
export function clearOfEntry(node: HTMLElement) {
  const observer = typeof ResizeObserver === 'function' ? new ResizeObserver(place) : null;
  let watched = new Set<Element>();

  function watch(next: Set<Element>) {
    for (const el of watched) if (!next.has(el)) observer?.unobserve(el);
    for (const el of next) if (!watched.has(el)) observer?.observe(el);
    watched = next;
  }

  function place() {
    const bars = [...document.querySelectorAll<HTMLElement>(ENTRY_BARS)];
    const around = bars.flatMap((bar) => {
      const pane = bar.closest('.terminal') ?? bar.parentElement;
      return pane ? [bar, pane] : [bar];
    });
    watch(new Set<Element>([node, ...around]));
    const { left, right } = node.getBoundingClientRect();
    const { bottom, maxHeight } = placeToasts({
      viewportHeight: window.innerHeight,
      left,
      right,
      height: node.scrollHeight,
      bars: bars.map((bar) => bar.getBoundingClientRect())
    });
    node.style.setProperty('--toast-bottom', `${bottom}px`);
    node.style.setProperty('--toast-max-height', `${maxHeight}px`);
  }

  place();
  window.addEventListener('resize', place);
  document.addEventListener('focusin', place);
  return {
    destroy() {
      observer?.disconnect();
      window.removeEventListener('resize', place);
      document.removeEventListener('focusin', place);
    }
  };
}
