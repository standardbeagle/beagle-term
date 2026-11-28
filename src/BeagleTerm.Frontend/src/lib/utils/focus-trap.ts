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

/** The app's last resort for a dialog closing with nowhere to return to: the command input. */
let appFallback: (() => void) | null = null;

/** Set once by the app shell; a dialog's own `fallback` takes precedence. */
export function setFocusTrapFallback(fn: (() => void) | null): void {
  appFallback = fn;
}

export interface FocusTrapOptions {
  /**
   * Where focus goes on close when the element that had it at open is gone (spec v11 §3.6: the
   * rail row for the request's host, else the terminal input). Called only when focus would
   * otherwise be left on nothing.
   */
  fallback?: () => void;
}

/**
 * Svelte action that keeps Tab/Shift+Tab inside `node`: past the last focusable it wraps
 * to the first, past the first it wraps to the last. Our dialogs are plain
 * <div role="dialog">, not <dialog showModal>, so nothing else keeps the rest of the page
 * out of the tab order.
 *
 * On close it gives focus back: to the element that had it when the dialog opened, if that is
 * still in the document, else to `fallback`. Only when focus was in the dialog (or nowhere) as it
 * closed — a close caused by the user clicking elsewhere leaves focus where they put it.
 */
export function focusTrap(node: HTMLElement, options: FocusTrapOptions = {}) {
  const opener = document.activeElement instanceof HTMLElement && document.activeElement !== document.body
    ? document.activeElement
    : null;
  let fallback = options.fallback;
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
    update(next: FocusTrapOptions = {}) {
      fallback = next.fallback;
    },
    destroy() {
      node.removeEventListener('keydown', handleKeydown);
      const active = document.activeElement;
      const focusWasHere = !active || active === document.body || node.contains(active);
      if (!focusWasHere) return;
      // After the dialog has left the DOM, so a focus inside it is not immediately lost again.
      queueMicrotask(() => {
        const now = document.activeElement;
        if (now && now !== document.body && now.isConnected && !node.contains(now)) return;
        if (opener?.isConnected && !node.contains(opener)) opener.focus();
        // An opener that cannot take focus any more (it is display:none now — the command input
        // while a terminal or chat is in front, or another desktop's) is no opener at all.
        if (!opener || document.activeElement !== opener) (fallback ?? appFallback)?.();
      });
    }
  };
}
