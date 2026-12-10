/**
 * Keeps a terminal's scrollbar on screen whenever it has history to scroll.
 *
 * xterm 6 draws its own scrollbar (VS Code's ScrollableElement) with visibility `Auto`: shown while
 * the pointer is over the terminal or it is scrolling, faded out otherwise. global.css used to force
 * the faded-out state (`.invisible.fade`) back to opaque, but that class only appears after the bar
 * has been SHOWN once: VS Code's visibility controller leaves a bar it never revealed as a bare
 * `.invisible`, the same class it uses for "nothing to scroll". So every terminal came up with wheel
 * scrolling and no bar until the pointer had once passed over it, and lost it again whenever its
 * history went away and came back (`clear`, a reset, the alternate screen).
 *
 * Setting the bar's visibility to `Visible` gives exactly the wanted rule from the controller itself:
 * shown whenever it is needed, hidden (`.invisible`) when there is nothing to scroll — an alternate-
 * screen program, a terminal whose output still fits. xterm has no public option for it, so this
 * reaches its viewport; every step is guarded, and a later xterm that moves it leaves the old
 * hover-to-show behaviour rather than an error.
 *
 * No import from `@xterm/xterm`: a unit test may not pull in the emulator (AGENTS.md § Gotchas).
 */

/** VS Code's `ScrollbarVisibility.Visible` (Auto = 1, Hidden = 2, Visible = 3). */
export const SCROLLBAR_VISIBLE = 3;

interface ScrollableElementLike {
  updateOptions(options: { vertical?: number }): void;
}

/** Returns true when the bar was set to stay visible. Call after `terminal.open()`. */
export function keepScrollbarVisible(terminal: unknown): boolean {
  const scrollable = (terminal as { _core?: { _viewport?: { _scrollableElement?: ScrollableElementLike } } })
    ?._core?._viewport?._scrollableElement;
  if (typeof scrollable?.updateOptions !== 'function') return false;
  try {
    scrollable.updateOptions({ vertical: SCROLLBAR_VISIBLE });
    return true;
  } catch {
    return false;
  }
}
