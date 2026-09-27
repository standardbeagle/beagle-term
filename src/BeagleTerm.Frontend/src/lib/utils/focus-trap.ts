const FOCUSABLE = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled])',
  'textarea:not([disabled])',
  'select:not([disabled])',
  '[tabindex]:not([tabindex="-1"])'
].join(',');

function visibleFocusables(node: HTMLElement): HTMLElement[] {
  return [...node.querySelectorAll<HTMLElement>(FOCUSABLE)].filter(
    (el) => el.offsetParent !== null || el === document.activeElement
  );
}

/**
 * Svelte action that keeps Tab/Shift+Tab inside `node`: past the last focusable it wraps
 * to the first, past the first it wraps to the last. Our dialogs are plain
 * <div role="dialog">, not <dialog showModal>, so nothing else keeps the rest of the page
 * out of the tab order.
 */
export function focusTrap(node: HTMLElement) {
  function handleKeydown(event: KeyboardEvent) {
    if (event.key !== 'Tab') return;
    const items = visibleFocusables(node);
    if (items.length === 0) {
      event.preventDefault();
      return;
    }
    const first = items[0];
    const last = items[items.length - 1];
    const active = document.activeElement;
    // The container itself is focusable (tabindex="-1"): clicking non-focusable text lands
    // focus on it, and that state must wrap like the edges — otherwise the browser's own
    // navigation walks to the page behind the dialog.
    if (event.shiftKey && (active === first || active === node || !node.contains(active))) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && (active === last || active === node || !node.contains(active))) {
      event.preventDefault();
      first.focus();
    }
  }
  node.addEventListener('keydown', handleKeydown);
  return {
    destroy() {
      node.removeEventListener('keydown', handleKeydown);
    }
  };
}
