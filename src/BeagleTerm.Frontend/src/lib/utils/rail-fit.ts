/**
 * Which of the rail's program rows have one line and which have two. A row has its whole title on a second line as long
 * as every row fits the list's height. When they do not all fit, only as many as it takes go down to one line: the ones
 * idle longest first, then the ones that work, and the one that needs the user never.
 *
 * Pure: it is asked when rows come or go and when the window's height changes, never because a state did
 * (DesktopTree.svelte), so nothing moves while the list is being read.
 */

/** What a second line adds to a row (`.d2` in NodeRow.svelte and its gap), at an interface text size. */
export const secondLinePx = (textPx: number) => (16 * textPx) / 14 + 1;

export interface FitRow {
  key: string;
  needs: boolean;
  /** When it went idle; undefined while it is doing something. */
  idleSince?: number;
}

/** The keys of the rows that get one line. `fullHeight` is the list's with a second line on every one of `rows`. */
export function oneLineRows(rows: readonly FitRow[], fullHeight: number, available: number, secondLine: number): Set<string> {
  const over = fullHeight - available;
  if (over <= 0 || available <= 0) return new Set();
  const order = rows.map((r, i) => ({ ...r, i })).filter((r) => !r.needs)
    .sort((a, b) => (a.idleSince ?? Infinity) - (b.idleSince ?? Infinity) || b.i - a.i);
  return new Set(order.slice(0, Math.ceil(over / secondLine)).map((r) => r.key));
}

/**
 * How much of a program's row its width has room for. The project's name is the last thing to give way:
 *
 * - `all`: the name and its state on the first line, what it is about on the second.
 * - `name`: the name has the first line to itself, and the second when it needs it; the state, then what it is about, are
 *   on what the name leaves. No row goes down to one line: the list scrolls instead.
 * - `tall`: the same with a smaller indent and tile.
 *
 * It comes from the width and the text size alone. A state, which changes by itself, must not change a row's height.
 */
export type RailRoom = 'all' | 'name' | 'tall';

/**
 * A row's indent, margin, padding and gap, and the list's scrollbar, counted also when it is not there: a list that gains
 * one must not change its rows. The tile grows with the text and is counted apart.
 */
const ROW_CHROME_PX = 73;
const TILE_PX = 22;
/** One character of the name and of the state, as a part of the interface text size (`--fs-title`, `--fs-label`, in a fixed-width font). */
const NAME_CH = 0.9 * 0.6;
const STATE_CH = 0.72 * 0.6;

export function railRoom(listWidth: number, textPx: number): RailRoom {
  const text = listWidth - ROW_CHROME_PX - (TILE_PX * textPx) / 14;
  // "beagle-term" beside "needs you 4m".
  if (text >= (11 * NAME_CH + 12 * STATE_CH) * textPx + 6) return 'all';
  return text >= 14 * NAME_CH * textPx ? 'name' : 'tall';
}

/**
 * How many lines a desktop's own name gets under its project's in a narrow list: two where one holds fewer than eleven
 * letters. From the width and the text size alone, like the room.
 */
export const ownNameLines = (listWidth: number, textPx: number): 1 | 2 =>
  listWidth - OWN_CHROME_PX < 11 * OWN_CH * textPx ? 2 : 1;
/** What a desktop's row has beside its names in the narrowest list, scrollbar included, and a character at `--fs-meta`. */
const OWN_CHROME_PX = 60;
const OWN_CH = 0.8 * 0.6;

/** This many columns of a name have room on a line of the narrowest list at the largest text. */
const LINE_FITS = 7;

/** Letters as they are read: an accent stored as a character of its own (a folder's name on a Mac) stays on its letter. */
const LETTERS = new Intl.Segmenter();

/** A character two columns wide. */
const WIDE = /[\u1100-\u115f\u2e80-\ua4cf\uac00-\ud7a3\uf900-\ufaff\ufe30-\ufe6f\uff00-\uff60\uffe0-\uffe6]|\p{Extended_Pictographic}/u;
/** Two such letters need twice the room on a tile. */
export const hasWide = (text: string) => WIDE.test(text);

/**
 * A project's name in the two parts it may be broken or cut between: `standardbeagle-` and `tools`. The first loses its
 * end and the second its start, so names that begin alike are still told apart. A name of a few letters, which fits the
 * narrowest list at the largest text, is one part. When two lines there can hold the whole name, both parts fit one:
 * `Desktop 1` breaks at its space, and `workspace demo`, whose first word is too long for a line, inside that word.
 */
export function nameParts(name: string): [string, string] {
  const chars = Array.from(LETTERS.segment(name), (s) => s.segment);
  const columns = (part: string[]) => part.reduce((sum, c) => sum + (WIDE.test(c) ? 2 : 1), 0);
  const total = columns(chars);
  if (total < 6) return [name, ''];
  const places = chars.slice(1).map((c, n) => {
    const before = chars[n];
    const head = columns(chars.slice(0, n + 1));
    return {
      at: n + 1,
      off: Math.abs(head - total / 2),
      divided: /[-_./\\: ]/.test(before) || (/\p{Ll}/u.test(before) && /\p{Lu}/u.test(c)),
      // The space a line ends with is not drawn.
      fits: head - (before === ' ' ? 1 : 0) <= LINE_FITS && total - head <= LINE_FITS
    };
  });
  const whole = places.filter((p) => p.fits);
  const from = whole.length > 0 ? whole : places;
  const divided = from.filter((p) => p.divided && (p.fits || p.off <= total / 4));
  const { at } = (divided.length > 0 ? divided : from).reduce((best, p) => (p.off <= best.off ? p : best));
  return [chars.slice(0, at).join(''), chars.slice(at).join('')];
}
