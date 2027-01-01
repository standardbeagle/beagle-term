/**
 * Whether keyboard input currently belongs to a terminal, and which chord still doesn't.
 *
 * A focused terminal is a keyboard sink: Esc, Ctrl+C, Ctrl+L, Ctrl+W, Ctrl+B, Ctrl+arrows and
 * the rest are the program's input, not the app's shortcuts. Two window-level listeners used to
 * take them first — `window-keys.ts`'s keybinding dispatcher (capture phase, so it ran before xterm
 * ever saw the event) and `Terminal.svelte`'s Ctrl+C/L/H handler. The result was a terminal that
 * could not interrupt, clear, or delete a word, and a `Ctrl+B` that switched sidebars instead of
 * reaching tmux.
 *
 * Both now defer to the terminal, which leaves exactly one problem: a keyboard user who focuses a
 * pane must still be able to leave it. Hence one reserved chord, and only one.
 */

/**
 * The single app shortcut that still wins while a terminal has focus: it ejects the keyboard from
 * the terminal to the command input of the same desktop (window-keys.ts). Pressed again — focus is no
 * longer in a terminal — it is its ordinary binding, cycling to the previous desktop. Ejecting to
 * the command bar rather than to another desktop keeps the user where they were.
 */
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
 * Alt+Arrow: move the keyboard to the neighbouring live pane (Terminal.svelte). While a desktop shows
 * a pane layout this is the app's even inside a focused terminal — the only way to walk between
 * terminal panes without the mouse — so a program in a pane does not get Alt+Arrow. Outside a pane
 * layout it is the program's, as before.
 */
export function isPaneNavChord(event: KeyboardEvent): boolean {
  return event.altKey && !event.ctrlKey && !event.shiftKey && !event.metaKey
    && (event.key === 'ArrowLeft' || event.key === 'ArrowRight' || event.key === 'ArrowUp' || event.key === 'ArrowDown');
}

/**
 * Ctrl+Shift+D / Ctrl+Shift+F: send the process in front to the dock, and go into the dock
 * (keybindings.svelte.ts `dock:send` / `dock:focus`). The app's even inside a focused terminal:
 * the process most worth docking is a running program, and it has the keyboard.
 *
 * Never an Alt+arrow: Claude Code uses Alt+arrows for its shells and subagents, and Shift+Alt
 * arrows are program input too. Plain Ctrl+D (EOF) and Ctrl+F stay the program's — Shift makes
 * this a different key event. Matched on the key's letter (event.key), lowercased for Shift.
 */
export function isDockChord(event: KeyboardEvent): boolean {
  if (!event.ctrlKey || !event.shiftKey || event.altKey || event.metaKey) return false;
  const k = event.key.toLowerCase();
  return k === 'd' || k === 'f';
}

/** Marks the container of a shown pane layout (Terminal.svelte's `.panes`). */
export const PANE_NAV_ATTR = 'data-pane-nav';

/** The event was pressed inside a shown pane layout of two or more panes. */
export function inPaneLayout(event: Pick<KeyboardEvent, 'target'>): boolean {
  const t = event.target as Element | null;
  return !!t && typeof t.closest === 'function' && t.closest(`[${PANE_NAV_ATTR}]`) !== null;
}

/** Alt+Arrow inside a pane layout: the app's pane navigation, whatever has focus. */
export function isPaneNavEvent(event: KeyboardEvent): boolean {
  return isPaneNavChord(event) && inPaneLayout(event);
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
  return isTerminalFocused(doc) && !isTerminalEscapeChord(event) && !isPaneNavEvent(event) && !isDockChord(event);
}

/**
 * The terminal's own side of the same rule: xterm's custom key handler (`attachCustomKeyEventHandler`)
 * for every live terminal. True lets xterm turn the key into program input; false drops it.
 *
 * Only the reserved escape chord, pane navigation and the dock pair (`isDockChord`) are refused —
 * App's capture-phase dispatcher acts on them before xterm sees them, and refusing them here as
 * well means xterm never also sends them as input. Nothing else is the app's while a terminal has
 * focus. The inline terminal used to refuse two more
 * things here, and both were dead keys:
 *  - **Escape**, which it took as "leave the terminal" (blur and refocus the command input). Esc
 *    never reached the program: vim could not leave insert mode and Claude Code could not be
 *    interrupted, in every live terminal — inline block, full screen, or a foregrounded tile.
 *  - **Every global keybinding** (Ctrl+B, Ctrl+W, Ctrl+T, Ctrl+Left/Right, F1, ...). App's
 *    dispatcher already stands down for a focused terminal (`shouldYieldToTerminal`), so refusing
 *    them here meant that neither the app nor the program received them.
 */
export function terminalTakesKey(event: KeyboardEvent): boolean {
  return !isTerminalEscapeChord(event) && !isPaneNavEvent(event) && !isDockChord(event);
}

/** Paste into a terminal: Ctrl+V, Ctrl+Shift+V, Shift+Insert. AltGr (Ctrl+Alt) and Meta are not. */
export function isTerminalPasteChord(event: KeyboardEvent): boolean {
  if (event.altKey || event.metaKey) return false;
  if (event.ctrlKey && (event.key === 'v' || event.key === 'V')) return true;
  return event.shiftKey && !event.ctrlKey && event.key === 'Insert';
}

/** Copy a terminal's selection: Ctrl+Shift+C, Ctrl+Insert (Ctrl+C is the program's interrupt). */
export function isTerminalCopyChord(event: KeyboardEvent): boolean {
  if (event.altKey || event.metaKey || !event.ctrlKey) return false;
  if (event.shiftKey && (event.key === 'c' || event.key === 'C')) return true;
  return !event.shiftKey && event.key === 'Insert';
}

/**
 * What a focused terminal does with a keydown that xterm did NOT turn into program input. xterm
 * cancels (preventDefault + stopPropagation) every key it sends, so these are the keys that would
 * otherwise fall through to the page and then to WebView2's own accelerators: Ctrl+Shift+R reloaded
 * the whole app, Ctrl+Shift+I/J/C opened DevTools, Ctrl+= / Ctrl+- / Ctrl+0 zoomed, Ctrl+P printed.
 * None of those is something a user typing into a program means.
 *
 *  - `paste` — leave the default alone: the browser's native `paste` event on xterm's textarea is
 *    how a paste reaches the program (reading the clipboard ourselves is permission-gated).
 *  - `copy`  — copy the terminal's selection.
 *  - `swallow` — a modified key the program did not take: keep it from the browser and the page.
 *  - `pass`  — anything that may still produce text (a plain key, AltGr, a dead key, an IME
 *    composition) or a lone modifier. Cancelling those would break typing, not protect it.
 */
export type UnclaimedTerminalKey = 'paste' | 'copy' | 'swallow' | 'pass';

const LONE_MODIFIERS = new Set(['Control', 'Shift', 'Alt', 'AltGraph', 'Meta', 'OS', 'CapsLock', 'NumLock', 'ScrollLock', 'Fn']);

export function unclaimedTerminalKey(event: KeyboardEvent, isWindows: boolean = isWindowsPlatform()): UnclaimedTerminalKey {
  if (isTerminalEscapeChord(event) || isPaneNavEvent(event) || isDockChord(event)) return 'pass';
  if (isTerminalPasteChord(event)) return 'paste';
  if (isTerminalCopyChord(event)) return 'copy';
  if (event.isComposing || event.key === 'Process' || event.key === 'Dead' || LONE_MODIFIERS.has(event.key)) return 'pass';
  // AltGr: Windows reports it as Ctrl+Alt; it types characters (@, €, { on many layouts).
  if (event.getModifierState?.('AltGraph') || (isWindows && event.ctrlKey && event.altKey && !event.metaKey)) return 'pass';
  if (event.ctrlKey || event.altKey || event.metaKey) return 'swallow';
  // An unmodified function key xterm has no sequence for (F13+): nothing in the page wants it either.
  if (/^F\d+$/.test(event.key)) return 'swallow';
  return 'pass';
}

function isWindowsPlatform(): boolean {
  return typeof navigator !== 'undefined' && /Win/i.test(navigator.platform ?? '');
}
