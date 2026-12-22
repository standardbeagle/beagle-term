/**
 * The keyboard on a question or notice panel — the window's question queue, its notice column, the
 * interview popup, and the phone's Needs you list. One model, matched here and nowhere else, so every
 * panel answers the same keys and the help shows one list (`PANEL_BINDINGS`).
 *
 * A panel's keys act only while focus is inside the panel, never in a terminal: each panel listens on
 * its own element (or, for a modal, while it is up). Bare letters never act in a text field — there a
 * letter is a letter — and Esc never answers a question: on a question it closes the view only.
 *
 *   1–9          pick option N
 *   Enter        confirm: the focused option, or the recommended one when none is picked yet; on a
 *                notice, its action or page. In an answer box Enter sends, Shift+Enter is a newline
 *   Space        toggle the focused option (a multi-select's checkbox; the button's own key)
 *   ←/→ ↑/↓      on an option: the previous / next option. Elsewhere: the previous / next panel
 *   J / K        the next / previous panel (always, outside a text field)
 *   Home / End   the first / last panel
 *   S, Alt+S     skip the question (Alt+S also from inside an answer box)
 *   R            mark a notice read
 *   D, Delete    dismiss a notice (its own act: never the Esc, never the ×)
 *   Esc          close the view, as its × does (panel-close.ts): nothing is answered, dismissed or
 *                skipped. In a LIST that is not a panel (the phone's Needs you) Esc on a notice row
 *                dismisses it (`escDismisses`)
 *   ?            this list
 *
 * The agent detail view's carousel (`AgentCarousel`) is a panel that pages too: its cards are the panels,
 * and Esc there collapses it to its strip (closing the view; nothing is answered or dismissed).
 */

export type PanelKind = 'question' | 'update';

export type PanelKeyAction =
  | { type: 'pick'; n: number }
  | { type: 'confirm' }
  | { type: 'submit-text' }
  | { type: 'option-next' }
  | { type: 'option-prev' }
  | { type: 'next' }
  | { type: 'prev' }
  | { type: 'first' }
  | { type: 'last' }
  | { type: 'skip' }
  | { type: 'mark-read' }
  | { type: 'dismiss' }
  | { type: 'close' }
  | { type: 'help' };

export interface PanelKeyContext {
  /** What the panel holds now. */
  kind: PanelKind;
  /** Focus is in a text field (an answer box, "something else"). */
  inText?: boolean;
  /** The text field is multi-line (Shift+Enter is its newline; Enter sends). */
  multiline?: boolean;
  /** Focus is on one of the question's options. */
  onOption?: boolean;
  /** This notice can be dismissed (D / Delete). */
  dismissible?: boolean;
  /** A list, not a panel: Esc on a dismissible notice row dismisses it rather than closing. */
  escDismisses?: boolean;
}

export interface KeyLike {
  key: string;
  code?: string;
  ctrlKey?: boolean;
  altKey?: boolean;
  metaKey?: boolean;
  shiftKey?: boolean;
  repeat?: boolean;
  isComposing?: boolean;
}

/** What a key does on a panel, or null when it is not the panel's (it goes on as it would). */
export function matchPanelKey(e: KeyLike, ctx: PanelKeyContext): PanelKeyAction | null {
  if (e.isComposing) return null;
  const question = ctx.kind === 'question';
  const ctrl = !!(e.ctrlKey || e.metaKey);

  // Alt+S: skip from anywhere in the panel, an answer box included (by code: Alt+S types ß on a Mac).
  if (e.altKey && !ctrl && (e.code === 'KeyS' || e.key.toLowerCase() === 's')) return question ? { type: 'skip' } : null;
  if (e.altKey) return null;

  if (e.key === 'Escape') {
    if (question) return { type: 'close' };
    return ctx.dismissible && ctx.escDismisses ? { type: 'dismiss' } : { type: 'close' };
  }

  if (ctx.inText) {
    // A one-line field and a multi-line answer box alike: Enter sends, Shift+Enter is a newline.
    if (e.key === 'Enter' && !e.shiftKey && question) return { type: 'submit-text' };
    return null;
  }

  if (ctrl) return null;

  if (question && !e.shiftKey && /^[1-9]$/.test(e.key)) return { type: 'pick', n: Number(e.key) };

  switch (e.key) {
    case 'Enter':
      return e.shiftKey ? null : { type: 'confirm' };
    case 'ArrowDown':
    case 'ArrowRight':
      return ctx.onOption ? { type: 'option-next' } : { type: 'next' };
    case 'ArrowUp':
    case 'ArrowLeft':
      return ctx.onOption ? { type: 'option-prev' } : { type: 'prev' };
    case 'Delete':
      return !question && ctx.dismissible ? { type: 'dismiss' } : null;
    case 'Home':
      return { type: 'first' };
    case 'End':
      return { type: 'last' };
    case '?':
      return { type: 'help' };
  }
  if (e.shiftKey) return null;
  switch (e.key.toLowerCase()) {
    case 'j':
      return { type: 'next' };
    case 'k':
      return { type: 'prev' };
    case 's':
      return question ? { type: 'skip' } : null;
    case 'r':
      return question ? null : { type: 'mark-read' };
    case 'd':
      return !question && ctx.dismissible ? { type: 'dismiss' } : null;
  }
  return null;
}

/** The keys, for the help popover and the window's help overlay. */
export const PANEL_BINDINGS: readonly { keys: string; description: string }[] = [
  { keys: '1–9', description: 'Pick option N' },
  { keys: 'Enter', description: 'Answer with the picked (or recommended) option; on a notice, its action' },
  { keys: 'Space', description: 'Toggle the focused option (pick several)' },
  { keys: 'Shift+Enter', description: 'New line in an answer box (Enter sends)' },
  { keys: '← → ↑ ↓', description: 'Move between options; off an option, the previous / next panel' },
  { keys: 'J / K', description: 'Next / previous panel' },
  { keys: 'Home / End', description: 'First / last panel' },
  { keys: 'S', description: 'Skip: come back to this question after the others (Alt+S in a text box)' },
  { keys: 'R', description: 'Mark a notice read' },
  { keys: 'D', description: 'Dismiss a notice' },
  { keys: 'Esc', description: 'Close the view, as × does (never answers or dismisses)' },
  { keys: '?', description: 'Show these keys' }
];

// ---------------------------------------------------------------------------------------------
// The DOM side, shared by every panel: options are the buttons of an option group (ChoiceKind's
// `.opts .pick`, the phone's `.options .option`), the send button is the panel's to name.
// ---------------------------------------------------------------------------------------------

const OPTION = '[role="radiogroup"] button, [role="group"].opts button, .options [role="checkbox"], .options [role="radio"]';

/** The question's option buttons, in order. */
export function optionsIn(root: ParentNode): HTMLElement[] {
  return Array.from(root.querySelectorAll<HTMLElement>(OPTION));
}

/** Whether `el` is one of `root`'s options. */
export function isOption(root: ParentNode, el: Element | null): boolean {
  return !!el && optionsIn(root).includes(el as HTMLElement);
}

/** Whether focus is somewhere typing goes. */
export function isTextField(el: Element | null): boolean {
  if (!el) return false;
  const tag = el.tagName.toLowerCase();
  if (tag === 'textarea' || (el as HTMLElement).isContentEditable) return true;
  if (tag !== 'input') return false;
  const type = ((el as HTMLInputElement).type || 'text').toLowerCase();
  return !['checkbox', 'radio', 'button', 'submit', 'reset', 'range'].includes(type);
}

/** Whether an option button is chosen (aria-pressed / aria-checked). */
export function isChosen(el: Element): boolean {
  return el.getAttribute('aria-pressed') === 'true' || el.getAttribute('aria-checked') === 'true';
}

/** Moves focus to the option `delta` away from the focused one, wrapping. */
export function moveOption(root: ParentNode, from: Element | null, delta: 1 | -1): void {
  const opts = optionsIn(root).filter((o) => !(o as HTMLButtonElement).disabled);
  if (!opts.length) return;
  const at = from ? opts.indexOf(from as HTMLElement) : -1;
  opts[(at + delta + opts.length) % opts.length].focus();
}

/** Picks option `n` (1-based): chooses it if it is not chosen yet (a multi-select toggles it) and focuses it. */
export function pickOptionN(root: ParentNode, n: number, multiple: boolean): boolean {
  const opt = optionsIn(root)[n - 1];
  if (!opt || (opt as HTMLButtonElement).disabled) return false;
  if (multiple || !isChosen(opt)) opt.click();
  opt.focus();
  return true;
}

/**
 * Enter on a question: the focused option is chosen (single choice), else — nothing chosen yet — the
 * recommended one; then `send` is pressed when it can be. Returns whether it sent.
 */
export function confirmQuestion(
  root: ParentNode,
  focused: Element | null,
  send: HTMLElement | null,
  opts: { multiple: boolean; recommended?: HTMLElement | null } = { multiple: false }
): boolean {
  const options = optionsIn(root);
  const onOption = focused && options.includes(focused as HTMLElement) ? (focused as HTMLElement) : null;
  if (onOption && !opts.multiple && !isChosen(onOption)) onOption.click();
  else if (!onOption && !options.some(isChosen) && opts.recommended && !isChosen(opts.recommended)) opts.recommended.click();
  if (send && !(send as HTMLButtonElement).disabled) {
    send.click();
    return true;
  }
  return false;
}
