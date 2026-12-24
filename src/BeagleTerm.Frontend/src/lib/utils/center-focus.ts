/**
 * Which element of a desktop's center takes the keyboard, and whether moving it there now would
 * take focus from somewhere the user put it. Pure DOM questions; the request/fulfil cycle that
 * asks them is `center-focus.svelte.ts`.
 *
 * The center is what a desktop shows in front: a PowerShell console (its command input), a
 * terminal process (its xterm), or an agent chat (its composer). Each answers "where do I type"
 * differently, and every way back to the desktop — the rail, the Inbox, a dock card, a desktop
 * switch, an overlay closing — used to answer it with the command input alone. That input is
 * `display: none` while a terminal or a chat is in front, so focus fell to the page body and the
 * user had to click the agent before typing.
 */

/** Marks a desktop's center root (Terminal.svelte), valued with the desktop id. */
export const CENTER_ROOT_ATTR = 'data-center-root';

/**
 * Marks a desktop's whole content (App.svelte's `.desktop-content`), valued with the desktop id.
 * Wider than the center: the editor, viewer and chat layers of a desktop live here too, and focus
 * in any of them is "on that desktop" for the per-desktop memory.
 */
export const DESKTOP_ATTR = 'data-desktop-id';

/** What the front of a center wants focused. */
export type CenterFocusSpec =
  /** A PowerShell console's command input; `connecting` while its session is on its way and it is disabled. */
  | { kind: 'input'; connecting?: boolean }
  /** A terminal: the xterm of this execution (null: whichever live one is in front); `connecting` as above. */
  | { kind: 'xterm'; executionId: string | null; connecting?: boolean }
  /** An agent chat: its composer, else (disabled mid-turn) the chat itself. */
  | { kind: 'chat'; processId: string }
  /** Nothing in front to type into. */
  | { kind: 'none' };

function byAttr(root: ParentNode, selector: string, attr: string, value: string): HTMLElement | null {
  for (const el of Array.from(root.querySelectorAll<HTMLElement>(selector))) {
    if (el.getAttribute(attr) === value) return el;
  }
  return null;
}

/** Not inside a parked (display:none) execution slot: a parked terminal is another process's. */
function inFront(el: Element): boolean {
  return el.closest('.exec-slot.parked') === null;
}

/**
 * The element `spec` names inside `root`, or null when it is not mounted yet (a chat still being
 * moved into its pane, a terminal whose block arrives once its session re-attaches).
 */
export function findCenterTarget(root: ParentNode | null | undefined, spec: CenterFocusSpec): HTMLElement | null {
  if (!root) return null;
  switch (spec.kind) {
    case 'none':
      return null;
    case 'input': {
      const slot = root.querySelector<HTMLElement>('.command-input-slot');
      if (!slot || slot.classList.contains('input-hidden')) return null;
      return slot.querySelector<HTMLElement>('textarea:not([disabled]), input:not([disabled])');
    }
    case 'xterm': {
      const scope = spec.executionId !== null
        ? byAttr(root, '[data-execution-id]', 'data-execution-id', spec.executionId)
        : null;
      if (spec.executionId !== null) {
        if (!scope || !inFront(scope)) return null;
        return scope.querySelector<HTMLElement>('.xterm-helper-textarea');
      }
      const all = Array.from(root.querySelectorAll<HTMLElement>('.xterm-helper-textarea')).filter(inFront);
      return all[all.length - 1] ?? null;
    }
    case 'chat': {
      const host = byAttr(root, '.agent-host', 'data-process-id', spec.processId);
      const chat = host?.querySelector<HTMLElement>('.ai-chat');
      if (!chat) return null;
      // The composer is disabled while a turn runs; the chat root is focusable (tabindex -1) and
      // is where its Ctrl+C handler listens, so the keyboard is still the agent's.
      return chat.querySelector<HTMLElement>('.input-area textarea:not([disabled])') ?? chat;
    }
  }
}

/** Hidden by an ancestor the app uses to hide a whole desktop or layer. */
function hiddenByAncestor(el: Element): boolean {
  return el.closest('[hidden], [aria-hidden="true"], .desktop-content.hidden, .overlay-layer.hidden') !== null;
}

const MODAL_SELECTOR = '[aria-modal="true"], dialog[open], [role="alertdialog"]';

/** The desktop whose content holds `el` (its `data-desktop-id`), if any. */
export function desktopOf(el: Element | null | undefined): string | null {
  if (!el || typeof (el as Element).closest !== 'function') return null;
  return (el as Element).closest(`[${DESKTOP_ATTR}]`)?.getAttribute(DESKTOP_ATTR) ?? null;
}

/**
 * Whether `el` can take focus where it stands: in the document, not inside a hidden desktop or
 * layer, not in a parked (display:none) execution slot, not disabled. A focus() on anything else
 * either does nothing or puts the keyboard somewhere the user cannot see.
 */
export function canTakeFocus(el: Element | null | undefined): el is HTMLElement {
  if (!(el instanceof HTMLElement) || !el.isConnected) return false;
  if (hiddenByAncestor(el) || !inFront(el)) return false;
  return !(el as HTMLButtonElement).disabled;
}

/**
 * Focus is in a place the user cannot type into any more: nowhere (the body), a field that was disabled, or an
 * element a desktop switch or a parked slot has hidden. The browser moves focus off a hidden element only
 * at its next style pass, so for a moment `activeElement` still names it — a key pressed then
 * would land in a desktop that is no longer on screen.
 */
export function focusIsLost(active: Element | null | undefined, doc: Document = document): boolean {
  if (focusIsIdle(active, doc)) return true;
  // A field disabled under the keyboard keeps focus until the browser moves it, and takes nothing typed meanwhile:
  // the command input is disabled while the program it just started has no session yet.
  if ((active instanceof HTMLTextAreaElement || active instanceof HTMLInputElement) && active.disabled) return true;
  return active instanceof Element && (hiddenByAncestor(active) || !inFront(active));
}

/**
 * A place the user types into: a text field, an editor, a terminal. Something that appears on its
 * own (a consent question, a chat an agent opened) must not take the keyboard from one of these —
 * the next keystroke the user meant for their terminal would answer it instead.
 */
export function isTypingTarget(el: Element | null | undefined): boolean {
  if (!(el instanceof HTMLElement)) return false;
  if (el.closest('.xterm')) return true;
  if (el.isContentEditable || el.closest('.cm-editor')) return true;
  if (el instanceof HTMLTextAreaElement) return !el.readOnly && !el.disabled;
  if (el instanceof HTMLInputElement) {
    return !el.readOnly && !el.disabled && !NON_TEXT_INPUTS.has(el.type);
  }
  return false;
}

const NON_TEXT_INPUTS = new Set([
  'button', 'checkbox', 'color', 'file', 'hidden', 'image', 'radio', 'range', 'reset', 'submit',
]);

/** The modal dialog holding `el`, if any. */
export function modalOf(el: Element | null | undefined): Element | null {
  if (!el || typeof (el as Element).closest !== 'function') return null;
  return (el as Element).closest(MODAL_SELECTOR);
}

/**
 * A dialog is up that owns the keyboard (Settings, Go To, a credential prompt, a confirm). The
 * center never takes focus out from under one; its request waits for the dialog to close.
 */
export function modalOpen(doc: Document = document, ignore?: (dialog: Element) => boolean): boolean {
  const candidates = doc.querySelectorAll(MODAL_SELECTOR);
  for (const el of Array.from(candidates)) {
    if (!el.isConnected || hiddenByAncestor(el)) continue;
    if (ignore?.(el)) continue;
    return true;
  }
  return false;
}

/** The center root that contains `el`, if any. */
export function centerRootOf(el: Element | null | undefined): HTMLElement | null {
  if (!el || typeof (el as Element).closest !== 'function') return null;
  return (el as Element).closest<HTMLElement>(`[${CENTER_ROOT_ATTR}]`);
}

/** Focus is nowhere in particular: the page body, or nothing. */
export function focusIsIdle(active: Element | null | undefined, doc: Document = document): boolean {
  return !active || active === doc.body || active === doc.documentElement;
}

/**
 * Whether the user has put focus somewhere of their own since a request was made from `origin`.
 *
 * Unchanged, idle (body), or already inside the center being focused: not moved. The origin
 * having left the document (a dialog that closed, a reattach button that was replaced) means the
 * focus that followed was the closing's doing, not the user's: not moved. Anything else — a field
 * in a panel, the rail, the dock's controls — is where the user went, and is left alone.
 */
export function focusMovedSince(
  origin: Element | null,
  active: Element | null,
  center: Element | null,
  doc: Document = document
): boolean {
  if (active === origin) return false;
  if (focusIsIdle(active, doc)) return false;
  if (center && active && center.contains(active)) return false;
  if (origin && !origin.isConnected) return false;
  return true;
}
