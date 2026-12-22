/**
 * The one rule for a panel's × (and its Esc): it closes the panel in ONE press, with at most one
 * confirmation, and that only when closing would really lose work.
 *
 * - One press. The × never moves to the next item, never dismisses, answers or ends anything on its
 *   way out, and never needs a second press after a first one did something else ("dismiss, then
 *   close"). Moving between items is its own control (‹ 1 of 5 ›); dismissing is its own button.
 * - Closing a view onto running work detaches it. An agent chat, a terminal, a widget panel keep
 *   running behind a closed view (ownership is not lifetime); ending the work is an act the user
 *   chooses by name ("End", "Kill"), never what the × does.
 * - Nothing to ask is the goal. What a panel holds is kept where it can be: an editor's unsaved draft
 *   is kept for its next open, a queued message stays in the queue. Only what truly cannot be kept is
 *   asked about, once, naming exactly what goes (`loses`).
 *
 * Every close control carries `data-panel-close`; `panel-close-invariant.test.ts` fails on a close
 * button that does not, on one whose handler dismisses, advances or ends work, and on a confirm in a
 * close handler that does not come through here.
 */

/** Asks the user a yes/no question; the browser's `confirm` unless a test supplies one. */
export type Confirm = (question: string) => boolean;

const browserConfirm: Confirm = (q) => (typeof globalThis.confirm === 'function' ? globalThis.confirm(q) : true);

export interface PanelClose {
  /**
   * What closing now would lose for good, in words the user knows ("your edits to notes.md"), or
   * null when nothing is lost. Asked at the press, never at render.
   */
  loses?: () => string | null;
  /** Closes the panel. Only closes: it detaches running work and keeps what can be kept. */
  close: () => void;
}

/** The one question a close may ask. */
export function lossQuestion(what: string): string {
  return `Close and lose ${what}? This cannot be undone.`;
}

/**
 * Closes the panel: at once when nothing is lost, else after one confirmation naming the loss.
 * Returns whether it closed.
 */
export function closePanel(panel: PanelClose, confirm: Confirm = browserConfirm): boolean {
  const lost = panel.loses?.() ?? null;
  if (lost && !confirm(lossQuestion(lost))) return false;
  panel.close();
  return true;
}
