/**
 * Focus in a list whose rows come, go and change places while the user is in it (the Inbox, the Backlog). The browser
 * drops focus to the page when the focused row is removed or moved, and the arrow keys then do nothing: this puts it
 * back on the same row, or on the row's neighbour when it is gone (`recoverFocus`).
 */
import { tick } from 'svelte';
import { recoverFocus } from './rail-keys';

export interface ListFocusOptions {
  root: () => HTMLElement | undefined;
  /** The rows' keys, in display order. */
  keys: () => string[];
  /** The row focus was last on. */
  current: () => string | null;
  focus: (key: string) => void;
  /** Whether something outside the list shows one of its rows in full: focus there still counts as in the list. */
  isBeside?: (el: Element) => boolean;
}

/** Call while a component initialises. Put the two handlers on the list's root. */
export function createListFocus(opts: ListFocusOptions) {
  /** Focus is in the list, or fell out of it only because its row went. */
  let held = false;
  /** Focus went from the list to a dialog over it: Go to is where the selected row's commands can be picked. */
  let behindDialog = false;
  let before: string[] = [];

  // Focus can also leave from what is shown beside the list, which the list's own handlers do not hear.
  $effect(() => {
    const moved = (e: FocusEvent) => {
      const to = e.target as Element;
      if (held && !opts.root()?.contains(to) && !opts.isBeside?.(to)) held = false;
    };
    document.addEventListener('focusin', moved);
    return () => document.removeEventListener('focusin', moved);
  });

  $effect(() => {
    const keys = opts.keys();
    const was = before;
    before = keys;
    if (!held) return;
    void tick().then(() => {
      const lost = opts.current();
      const root = opts.root();
      const active = document.activeElement;
      if (!held || !root || !lost) return;
      const there = keys.includes(lost);
      if (active !== document.body && (there || !root.contains(active))) return;
      const next = there ? lost : recoverFocus(was, keys, lost, () => false);
      if (next) opts.focus(next);
      else root.focus();
    });
  });

  return {
    /** Whether a command may act on the selected row: the user can see which one it is. */
    holds: (fromSearch: boolean): boolean =>
      !!opts.root()?.contains(document.activeElement) || (fromSearch && behindDialog),
    onfocusin: () => {
      held = true;
      behindDialog = false;
    },
    onfocusout: (e: FocusEvent) => {
      const to = e.relatedTarget as Element | null;
      if (!to || opts.root()?.contains(to) || opts.isBeside?.(to)) return;
      held = false;
      behindDialog = !!to.closest('[role="dialog"]');
    }
  };
}
