/**
 * What Shift+Enter sends to the program in a terminal.
 *
 * xterm.js has no encoding for Shift+Enter: it sends `\r`, exactly what Enter sends, so a program
 * cannot tell them apart. Claude Code (and other line editors that take Shift+Enter as "new line,
 * don't submit") therefore saw a submit. Terminals that support the kitty keyboard protocol report
 * the modifier; the rest are configured to send Alt+Enter (`ESC CR`) instead — which is exactly the
 * binding Claude Code's own `/terminal-setup` installs in VS Code and Zed (`"\u001b\r"`). Claude
 * reads `ESC CR` as a new line.
 *
 * The cost: to a program that does not treat Alt+Enter as a line break, Shift+Enter is no longer
 * Enter (GNU readline at a bash prompt, for one). `enter` restores xterm's own behaviour.
 */
export type ShiftEnterMode = 'newline' | 'enter';

/** Alt+Enter: ESC, then carriage return. */
export const SHIFT_ENTER_NEWLINE = '\x1b\r';

/**
 * The bytes to send in place of xterm's own for this event, or null to leave the event to xterm.
 * Only a plain Shift+Enter keydown is taken — Ctrl/Alt/Meta+Shift+Enter keep their own meaning,
 * and a key that completes an IME composition belongs to the composition.
 */
export function shiftEnterSequence(event: KeyboardEvent, mode: ShiftEnterMode): string | null {
  if (mode !== 'newline') return null;
  if (event.type !== 'keydown' || event.key !== 'Enter' || event.isComposing) return null;
  if (!event.shiftKey || event.ctrlKey || event.altKey || event.metaKey) return null;
  return SHIFT_ENTER_NEWLINE;
}

/** True for the keypress/keyup halves of a Shift+Enter whose keydown was taken. */
export function isShiftEnterCompanion(event: KeyboardEvent, mode: ShiftEnterMode): boolean {
  return mode === 'newline' && event.type !== 'keydown' && event.key === 'Enter' &&
    event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey;
}
