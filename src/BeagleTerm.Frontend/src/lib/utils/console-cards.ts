/**
 * How tall each interactive card in the console's list is (docs/features/cli.md, Decision 2):
 *
 * - the only live item: it fills (no ceiling — the card is as tall as the terminal it holds);
 * - the focused card, with other live items: `focus`, 60 % of the list's view, at least 12 rows;
 * - every other card: a 3-line `glance` of its live last lines.
 *
 * A card that needs you is never a glance (it gets the focused size). A card the user sized — dragged its bottom
 * edge, or chose `⋯ → Fill the console` — is left at that size.
 *
 * None of these resizes the program: a card size is a window onto a terminal that keeps its rows (`cardWindow`).
 * The focused card is the last one the user focused while it is live, else the newest card.
 */
export type CardSize = 'fill' | 'focus' | 'glance';

export interface CardInput {
  /** The card's execution id. */
  id: string;
  needsYou: boolean;
}

/**
 * @param cards        the live interactive cards, in list order (oldest first)
 * @param liveCount    every live item in the console (cards and running commands)
 * @param focused      the execution the user last focused, if any
 * @param userSized    cards the user sized themselves
 */
export function cardSizes(cards: readonly CardInput[], liveCount: number, focused: string | null, userSized: ReadonlySet<string>): Map<string, CardSize> {
  const sizes = new Map<string, CardSize>();
  if (cards.length === 0) return sizes;
  if (liveCount <= 1 && cards.length === 1) {
    sizes.set(cards[0].id, 'fill');
    return sizes;
  }
  const front = cards.some((c) => c.id === focused) ? focused : cards[cards.length - 1].id;
  for (const c of cards) {
    if (userSized.has(c.id)) sizes.set(c.id, 'fill');
    else if (c.id === front || c.needsYou) sizes.set(c.id, 'focus');
    else sizes.set(c.id, 'glance');
  }
  return sizes;
}

/** The focused card's ceiling: 60 % of the list's view. (Its 12-row floor is the terminal's to apply, in rows.) */
export function focusCeilingPx(viewHeightPx: number): number {
  return Math.max(0, Math.round(viewHeightPx * 0.6));
}

/** Rows a glance shows, and the focused card's floor, in rows. */
export const GLANCE_ROWS = 3;
export const FOCUS_MIN_ROWS = 12;

/**
 * How tall a card's window onto its terminal may be, in px (`cardWindow` slides the terminal under it).
 *
 * A glance is its last 3 rows; the focused card is `focusPx`, never under 12 rows. A full-screen program (the
 * alternate screen) is the exception for the focused card: what it shows is ONE frame, drawn from its top row, so a
 * window onto its bottom 60 % cut off the frame's title, with nothing to scroll back to (the alternate screen has no
 * scrollback). Claude Code's /usage was the report: its dialog fills the terminal, the title and tabs on its first
 * rows. The focused card of such a program is its whole screen, as a native terminal shows it. Still a window, never
 * a resize: the program keeps its rows.
 *
 * @param screen  the terminal's row count and whether it is on the alternate screen now
 */
export function cardCeilingPx(
  size: 'focus' | 'glance',
  focusPx: number,
  cellHeight: number,
  screen: { rows: number; alternate: boolean },
): number {
  if (size === 'glance') return GLANCE_ROWS * cellHeight;
  if (screen.alternate) return Math.max(screen.rows, FOCUS_MIN_ROWS) * cellHeight;
  return Math.max(focusPx, FOCUS_MIN_ROWS * cellHeight);
}
