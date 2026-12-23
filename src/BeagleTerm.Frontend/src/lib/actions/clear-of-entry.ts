import { placeToasts } from '$lib/utils/toast-placement';

/** The places the user types in (a terminal's command bar, a chat's entry), and the leader's menu while it is read. */
const KEEP_CLEAR = '.command-input, .input-area, .leader-menu';

/**
 * Keeps the notifications in the corner clear of {@link KEEP_CLEAR} (`placeToasts` has the rule), by setting
 * `--toast-bottom` and `--toast-max-height` on the stack.
 *
 * Nothing here runs on a timer: a notification that waits for the user can be open for hours. It measures when the
 * stack, a bar or anything around one changes size (a split, a dragged divider, a question in the bar, another
 * desktop), when the window does, when the focus moves (a chat that opens over a pane takes it), and when `_trigger`
 * changes: the leader's menu opens without any of these.
 */
export function clearOfEntry(node: HTMLElement, _trigger?: unknown) {
  const observer = typeof ResizeObserver === 'function' ? new ResizeObserver(place) : null;
  let watched = new Set<Element>();

  function watch(next: Set<Element>) {
    for (const el of watched) if (!next.has(el)) observer?.unobserve(el);
    for (const el of next) if (!watched.has(el)) observer?.observe(el);
    watched = next;
  }

  function place() {
    const bars = [...document.querySelectorAll<HTMLElement>(KEEP_CLEAR)];
    const sized = new Set<Element>([node]);
    for (const bar of bars) {
      // Everything up to the desktop: a dragged divider resizes a pane inside the terminal, and only moves the bar.
      for (let el: Element | null = bar; el && el !== document.body; el = el.parentElement) {
        sized.add(el);
        if (el.classList.contains('desktop-content')) break;
      }
    }
    watch(sized);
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
    update: place,
    destroy() {
      observer?.disconnect();
      window.removeEventListener('resize', place);
      document.removeEventListener('focusin', place);
    }
  };
}
