/**
 * The pane's corner (PaneCorner.svelte): the status a pane has that has no other home, floating over the output area's
 * corner instead of taking a row between the output and the command bar. Nothing renders between those two: the
 * output's last line sits directly on the bar (docs/features/cli.md, "Nothing between the output and the entry").
 *
 * What it carries, and why each has no other home:
 * - the undo offer for the last move (10 s);
 * - commands waiting for a machine that is still connecting (or asking before they run): nothing runs, so the list of
 *   running work does not hold them;
 * - the full live list, opened from the console header's count or `Ctrl+Alt+L`.
 * The console's needs-you items are not here: they are buttons in its header (ConsoleHeader). They stand for as long as
 * the question does, and over a list too short to scroll they covered the first blocks' own buttons all that time.
 * The busy line ("Running… (N queued)", `Background`, `Stop all`) is not here: the bar's own text already says what
 * runs, and its two controls sit at the bar's end (CommandInput) — floating over the list's top they covered the
 * newest running block's own Stop. The rest of the old live strip — the working chips, `+N more`, `⊘ N`, the filter and the count — repeated the
 * console header and the blocks themselves, and is gone.
 */

export interface CornerContent {
  undo: boolean;
  /** Commands accepted and not started. */
  waiting?: number;
  listOpen: boolean;
}

/** Whether the corner shows at all: never as an empty box. */
export function cornerVisible(c: CornerContent): boolean {
  return c.undo || (c.waiting ?? 0) > 0 || c.listOpen;
}

/**
 * Which corner: away from the newest output. With the entry at the bottom the newest line is at the bottom, so the
 * corner is the top one; with the entry at the top the list runs newest first and the corner is the bottom one.
 */
export function cornerEdge(entryAtTop: boolean): 'top' | 'bottom' {
  return entryAtTop ? 'bottom' : 'top';
}

/** How long the corner stays faded after the output under it last scrolled. */
export const CORNER_FADE_MS = 900;

/**
 * Faded while the output under it scrolls (it is in the reader's way then), unless the pointer or the keyboard is on
 * it — then it is what the user is using — or a command in it asks before it runs.
 */
export function cornerFaded(s: { scrolling: boolean; hovered: boolean; focused: boolean; asks: boolean }): boolean {
  return s.scrolling && !s.hovered && !s.focused && !s.asks;
}
