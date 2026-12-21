/**
 * The pane's corner (PaneCorner.svelte): the status a pane has that has no other home, floating over the output area's
 * corner instead of taking a row between the output and the command bar. Nothing renders between those two: the
 * output's last line sits directly on the bar (docs/features/cli.md, "Nothing between the output and the entry").
 *
 * What it carries, and why each has no other home:
 * - the busy line's queue: how many commands wait behind the running one, `Background` and `Stop all` (the running
 *   block's own header has its spinner and Stop; the queue is nobody's);
 * - the console's needs-you items, each a button that goes to it wherever it moved (the header only counts them);
 * - the undo offer for the last move (10 s);
 * - the full live list, opened from the console header's count or `Ctrl+Alt+L`.
 * The rest of the old live strip — the working chips, `+N more`, `⊘ N`, the filter and the count — repeated the
 * console header and the blocks themselves, and is gone.
 */

export interface CornerContent {
  /** A command is running (after the busy debounce); null when idle. */
  busy: { queued: number } | null;
  needsYou: number;
  undo: boolean;
  listOpen: boolean;
}

/** Whether the corner shows at all: never as an empty box. */
export function cornerVisible(c: CornerContent): boolean {
  return !!c.busy || c.needsYou > 0 || c.undo || c.listOpen;
}

/** `Running`, `Running · 2 queued`. */
export function busyText(queued: number): string {
  return queued > 0 ? `Running · ${queued} queued` : 'Running';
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
 * it — then it is what the user is using — or something in it needs the user.
 */
export function cornerFaded(s: { scrolling: boolean; hovered: boolean; focused: boolean; needsYou: number }): boolean {
  return s.scrolling && !s.hovered && !s.focused && s.needsYou === 0;
}
