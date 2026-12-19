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
