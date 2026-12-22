/**
 * Turns the daemon's styled preview runs into CSS for a docked card's miniature.
 *
 * The daemon sends colour as DATA — a palette index (0-255), a "#rrggbb" string (true colour, or a
 * palette entry the program redefined), or nothing for the default — and this module is the only
 * place that decides what those look like. Indices 0-15 resolve to the active theme's `--ansi-*`
 * variables so the miniature matches the real terminal; 16-255 are the standard xterm cube and
 * greyscale, which no theme overrides.
 *
 * Everything here comes from a remote host, so a value is validated before it reaches a `style`
 * attribute: a malformed colour is dropped (the default shows), never interpolated.
 */

/** One run of cells with a shared style, as sent by `process.preview`. */
export interface PreviewRun {
  /** Text of the run. */
  t: string;
  /** Palette index, "#rrggbb", or absent for the default foreground. */
  fg?: number | string | null;
  /** Palette index, "#rrggbb", or absent for the default background. */
  bg?: number | string | null;
  /** Bit set: 1 bold, 2 dim, 4 italic, 8 underline, 16 inverse, 32 strikethrough, 64 invisible. */
  a?: number;
  /** The run's OSC 8 hyperlink, when the program drew one; the daemon sends http(s) addresses only. */
  href?: string;
}

const ANSI_VARS = [
  'black', 'red', 'green', 'yellow', 'blue', 'magenta', 'cyan', 'white',
  'bright-black', 'bright-red', 'bright-green', 'bright-yellow',
  'bright-blue', 'bright-magenta', 'bright-cyan', 'bright-white'
] as const;

const HEX = /^#[0-9a-f]{6}$/i;

/** xterm's 6x6x6 colour cube steps. */
const CUBE = [0, 95, 135, 175, 215, 255];

/** A CSS colour for a daemon colour, or undefined for "the default" (and for anything malformed). */
export function previewColor(value: number | string | null | undefined): string | undefined {
  if (typeof value === 'string') return HEX.test(value) ? value : undefined;
  if (typeof value !== 'number' || !Number.isInteger(value) || value < 0 || value > 255) return undefined;
  if (value < 16) return `var(--ansi-${ANSI_VARS[value]})`;
  if (value < 232) {
    const n = value - 16;
    return `rgb(${CUBE[Math.floor(n / 36)]}, ${CUBE[Math.floor(n / 6) % 6]}, ${CUBE[n % 6]})`;
  }
  const grey = 8 + (value - 232) * 10;
  return `rgb(${grey}, ${grey}, ${grey})`;
}

export const ATTR = {
  bold: 1,
  dim: 2,
  italic: 4,
  underline: 8,
  inverse: 16,
  strike: 32,
  invisible: 64
} as const;

export interface PreviewDefaults {
  /** CSS for the panel's default foreground (the program's OSC 10 colour, else the theme's). */
  fg: string;
  /** CSS for the panel's default background. */
  bg: string;
}

/**
 * The inline style for one run, or '' when it is plain. Inverse swaps the two colours, using the
 * panel defaults where a side is unset: the swap is the whole meaning of the attribute.
 */
export function runStyle(run: PreviewRun, defaults: PreviewDefaults): string {
  const attrs = Number.isInteger(run.a) ? (run.a as number) : 0;
  let fg = previewColor(run.fg);
  let bg = previewColor(run.bg);

  if (attrs & ATTR.inverse) {
    [fg, bg] = [bg ?? defaults.bg, fg ?? defaults.fg];
  }
  if (attrs & ATTR.invisible) fg = 'transparent';

  const css: string[] = [];
  if (fg) css.push(`color:${fg}`);
  if (bg) css.push(`background-color:${bg}`);
  if (attrs & ATTR.bold) css.push('font-weight:700');
  if (attrs & ATTR.dim) css.push('opacity:0.6');
  if (attrs & ATTR.italic) css.push('font-style:italic');
  const decorations = [attrs & ATTR.underline ? 'underline' : '', attrs & ATTR.strike ? 'line-through' : '']
    .filter(Boolean)
    .join(' ');
  if (decorations) css.push(`text-decoration:${decorations}`);
  return css.join(';');
}

/** The runs of a screen if they describe every row; null makes the card fall back to plain text. */
export function usableRuns(runs: unknown, rows: number): PreviewRun[][] | null {
  if (!Array.isArray(runs) || runs.length !== rows) return null;
  for (const row of runs) {
    if (!Array.isArray(row)) return null;
    for (const run of row) if (!run || typeof run.t !== 'string') return null;
  }
  return runs as PreviewRun[][];
}

/** A screen the daemon described, ready to draw: its colours checked, its styled rows only when they cover it. */
export interface Miniature {
  cols: number;
  rows: number;
  lines: string[];
  runs: PreviewRun[][] | null;
  fg: string | undefined;
  bg: string | undefined;
  defaults: PreviewDefaults;
}

interface ScreenFacts {
  cols: number;
  rows: number;
  lines: string[];
  runs?: PreviewRun[][];
  fg?: string | null;
  bg?: string | null;
}

/**
 * The miniature of a daemon's screen, or null when it described none (the plain tail is drawn then). Styled runs only
 * when they describe every row; otherwise the plain lines, as for a daemon that predates colour. The program's own
 * default colours (OSC 10/11) win over the theme's.
 */
export function miniatureOf(s: ScreenFacts | null | undefined): Miniature | null {
  if (!s || !(s.cols > 0) || !(s.rows > 0) || s.lines.length !== s.rows) return null;
  const fg = previewColor(s.fg);
  const bg = previewColor(s.bg);
  return {
    cols: s.cols, rows: s.rows, lines: s.lines, runs: usableRuns(s.runs, s.rows), fg, bg,
    defaults: { fg: fg ?? 'currentColor', bg: bg ?? 'var(--term-bg, #000)' }
  };
}
