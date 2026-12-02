/**
 * Whether an AUTOMATIC focus may take the keyboard from wherever it is now.
 *
 * The command input focuses itself on three events nobody asked it to: it mounts, its session
 * becomes ready, a command finishes. All three are asynchronous — a new desktop's session comes up
 * a moment after its tab is activated — so each could land while the user was typing somewhere
 * else, and the text field they were in lost focus mid-word. For the desktop tab's rename box
 * that was worse than a lost caret: its blur COMMITS, so a double-click on a tab whose session
 * was still connecting opened the rename and closed it again unchanged (desktop-persistence
 * "active desktop restored on reload" failed on exactly this, about one run in five).
 *
 * A terminal is not "another text field": xterm takes focus on a hidden helper textarea, and a
 * command that finishes is usually the TUI that had it — handing the keyboard back to the command
 * line is the point of the refocus. A user-initiated focus (a click, a shortcut) never asks this.
 */
export function isTypingElsewhere(own: Element | null | undefined, doc: Document = document): boolean {
  const active = doc.activeElement;
  if (!active || active === own || active === doc.body) return false;
  if (typeof (active as Element).closest !== 'function') return false;
  const el = active as HTMLElement;
  // A modal dialog (the interview popup, Settings) holds the keyboard on any control, a button
  // included: a command finishing behind it must not pull focus out from under the user.
  if (el.closest('[aria-modal="true"]')) return true;
  if (el.closest('.xterm')) return false;
  if (el.isContentEditable) return true;
  if (el instanceof HTMLTextAreaElement) return !el.readOnly && !el.disabled;
  if (el instanceof HTMLInputElement) {
    return !el.readOnly && !el.disabled && !NON_TEXT_INPUTS.has(el.type);
  }
  return false;
}

const NON_TEXT_INPUTS = new Set([
  'button', 'checkbox', 'color', 'file', 'hidden', 'image', 'radio', 'range', 'reset', 'submit',
]);
