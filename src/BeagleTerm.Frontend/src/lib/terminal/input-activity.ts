/**
 * Whether the user is typing right now, anywhere in the window.
 *
 * Typing is the one interaction whose latency a user feels on every key, and on a slow machine
 * (a 4-core tablet with eight terminals, six of them `htop`) it competed with work nobody was
 * waiting for: background terminals parsing their redraws, docked-card previews re-rendering a
 * screenful each every 2s. Work that can wait reads {@link isUserTyping} and waits — the output
 * gate slows the terminals that do not have the keyboard, the preview poll skips a tick — so the
 * keystroke's own handler, and the echo coming back for it, find the main thread free.
 *
 * Fed by one passive capture-phase `keydown` listener on the window (installed on first import,
 * so it sees keys bound for xterm's textarea, a chat's textarea and the command bar alike) plus
 * explicit {@link noteUserInput} calls from paths a keydown does not cover (paste into a terminal).
 *
 * Kept free of imports so anything can read it, and unit tests can drive it with their own clock.
 */

/** How long after the last key the user still counts as typing. A pause longer than this is a pause. */
export const TYPING_WINDOW_MS = 600;

let lastInputAt = Number.NEGATIVE_INFINITY;

function clock(): number {
  return typeof performance !== 'undefined' ? performance.now() : Date.now();
}

/** The user just typed (or pasted). */
export function noteUserInput(now: number = clock()): void {
  lastInputAt = now;
}

/** True within {@link TYPING_WINDOW_MS} of the last key. */
export function isUserTyping(now: number = clock()): boolean {
  return now - lastInputAt < TYPING_WINDOW_MS;
}

/** Test seam: forget the last key. */
export function resetUserInput(): void {
  lastInputAt = Number.NEGATIVE_INFINITY;
}

let installed = false;

/** Installs the window listener once. Called at import; safe to call again. */
export function installInputActivity(target: Pick<Window, 'addEventListener'> | undefined =
  typeof window !== 'undefined' ? window : undefined): void {
  if (installed || !target) return;
  installed = true;
  // Modifier-only presses (Shift held for a capital) are still typing; nothing is filtered.
  target.addEventListener('keydown', () => noteUserInput(), { capture: true, passive: true });
}

installInputActivity();
