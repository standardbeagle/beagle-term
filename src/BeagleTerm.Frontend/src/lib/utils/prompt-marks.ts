/**
 * Bookkeeping for a terminal's OSC 133 prompt markers (pty-setup.ts), kept apart from it so it can
 * be unit-tested without importing the module that drags in xterm (see AGENTS.md: no unit test may
 * import `@xterm/xterm`).
 *
 * A terminal leaves one marker per prompt for its whole life. xterm disposes a marker when its line
 * scrolls out of the scrollback, but the list holding it kept the dead entry — one per command, for
 * as long as the terminal stayed open, which for a page left up for days is unbounded.
 */

/** The part of xterm's `IMarker` this needs. */
export interface DisposableMarker {
  readonly isDisposed: boolean;
  dispose(): void;
}

/**
 * Ceiling on prompt marks kept per terminal. A marker only lives while its line is in the
 * scrollback, so the live count is already bounded by the scrollback length; this bounds the list
 * even if xterm stopped disposing them. The oldest go first, and are disposed, so their decoration
 * goes with them.
 */
export const MAX_PROMPT_MARKS = 1000;

/** Appends a prompt and drops every entry whose marker xterm has disposed, then enforces the cap. */
export function addPromptMark<T extends { marker: DisposableMarker }>(
  prompts: T[],
  entry: T,
  cap: number = MAX_PROMPT_MARKS
): void {
  prompts.push(entry);
  let kept = 0;
  for (const prompt of prompts) {
    if (!prompt.marker.isDisposed) prompts[kept++] = prompt;
  }
  prompts.length = kept;
  const overflow = prompts.length - cap;
  if (overflow > 0) {
    for (const old of prompts.splice(0, overflow)) old.marker.dispose();
  }
}
