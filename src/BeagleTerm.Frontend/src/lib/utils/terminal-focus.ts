/**
 * Whether keyboard input currently belongs to a terminal, and which chord still doesn't.
 *
 * A focused terminal is a keyboard sink: Esc, Ctrl+C, Ctrl+L, Ctrl+W, Ctrl+B, Ctrl+arrows and
 * the rest are the program's input, not the app's shortcuts. Two window-level listeners used to
 * take them first — `App.svelte`'s keybinding dispatcher (capture phase, so it ran before xterm
 * ever saw the event) and `Terminal.svelte`'s Ctrl+C/L/H handler. The result was a terminal that
 * could not interrupt, clear, or delete a word, and a `Ctrl+B` that switched sidebars instead of
 * reaching tmux.
 *
 * Both now defer to the terminal, which leaves exactly one problem: a keyboard user who focuses a
 * pane must still be able to leave it. Hence one reserved chord, and only one.
 */

/** The single app shortcut that still wins while a terminal has focus. */
export const TERMINAL_ESCAPE_CHORD = 'Ctrl+Shift+Tab';

/**
 * True when the event is the reserved escape chord.
 *
 * Matched on modifiers and key rather than on a keybinding signature so it cannot silently stop
 * working if the user rebinds desktop cycling: this chord is the way out of a terminal, and it
 * has to hold regardless of configuration.
 */
export function isTerminalEscapeChord(event: KeyboardEvent): boolean {
  return event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && event.key === 'Tab';
}

/**
 * True when focus is inside an xterm instance.
 *
 * xterm puts its `xterm` class on the container it is opened into and takes focus on a hidden
 * `.xterm-helper-textarea` inside it, so the focused element is always a descendant of the
 * container. Walking up from `activeElement` therefore covers the textarea, the screen, and any
 * addon element without naming them individually.
 *
 * `closest` is called defensively: `activeElement` can be a non-Element (or null) while the
 * document is tearing down, and a global key handler must never be the thing that throws.
 */
export function isTerminalFocused(doc: Document = document): boolean {
  const active = doc.activeElement;
  if (!active || typeof (active as Element).closest !== 'function') return false;
  return (active as Element).closest('.xterm') !== null;
}

/**
 * True when a window-level shortcut handler should stand down and let the terminal have the key.
 */
export function shouldYieldToTerminal(event: KeyboardEvent, doc: Document = document): boolean {
  return isTerminalFocused(doc) && !isTerminalEscapeChord(event);
}
