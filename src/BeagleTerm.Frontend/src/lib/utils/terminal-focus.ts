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
 *
 * Every window/document keydown listener that acts on a key a terminal program could want
 * (Escape included — it is how vim leaves insert mode and how Claude Code interrupts a turn)
 * asks this first. A side panel that closes on Escape while the terminal beside it keeps
 * focus would otherwise eat the keystroke's meaning even though xterm also received it.
 */
export function shouldYieldToTerminal(event: KeyboardEvent, doc: Document = document): boolean {
  return isTerminalFocused(doc) && !isTerminalEscapeChord(event);
}

/**
 * The terminal's own side of the same rule: xterm's custom key handler (`attachCustomKeyEventHandler`)
 * for every live terminal. True lets xterm turn the key into program input; false drops it.
 *
 * Only the reserved escape chord is refused — App's capture-phase dispatcher acts on it before
 * xterm sees it, and refusing it here as well means xterm never also sends it as input. Nothing
 * else is the app's while a terminal has focus. The inline terminal used to refuse two more
 * things here, and both were dead keys:
 *  - **Escape**, which it took as "leave the terminal" (blur and refocus the command input). Esc
 *    never reached the program: vim could not leave insert mode and Claude Code could not be
 *    interrupted, in every live terminal — inline block, full screen, or a foregrounded tile.
 *  - **Every global keybinding** (Ctrl+B, Ctrl+W, Ctrl+T, Ctrl+Left/Right, F1, ...). App's
 *    dispatcher already stands down for a focused terminal (`shouldYieldToTerminal`), so refusing
 *    them here meant that neither the app nor the program received them.
 */
export function terminalTakesKey(event: KeyboardEvent): boolean {
  return !isTerminalEscapeChord(event);
}
