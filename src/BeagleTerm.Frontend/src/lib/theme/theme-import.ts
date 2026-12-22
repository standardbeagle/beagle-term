/**
 * Import a terminal colour scheme from Ghostty (`key = value` config) or iTerm2 (`.itermcolors`
 * plist) into a BeagleTerm theme.
 *
 * Only the terminal's own colours come across: background, foreground, cursor, selection and the
 * 16 ANSI colours. The app chrome keeps the shipped dark or light theme it is based on (chosen by
 * the scheme's background), because a terminal palette says nothing about the contrast of buttons
 * and panels, and borrowing it would make those unreadable on some schemes. Pure: no DOM.
 */
import type { Theme } from './registry';
import type { TokenMap } from './slots';

export interface TerminalPalette {
  background?: string;
  foreground?: string;
  cursor?: string;
  cursorText?: string;
  selectionBackground?: string;
  selectionForeground?: string;
  /** Index 0-15 -> #rrggbb. Sparse when the source names only some. */
  ansi: Record<number, string>;
}

const HEX = /^#?([0-9a-fA-F]{6})$/;

/** `#rrggbb` from `rrggbb`/`#rrggbb`, else undefined (named colours and short forms are not guessed). */
export function normalizeHex(value: string): string | undefined {
  const m = HEX.exec(value.trim());
  return m ? `#${m[1].toLowerCase()}` : undefined;
}

export function parseGhostty(text: string): TerminalPalette {
  const p: TerminalPalette = { ansi: {} };
  for (const raw of text.split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq < 0) continue;
    const key = line.slice(0, eq).trim();
    const value = line.slice(eq + 1).trim();
    if (key === 'palette') {
      const m = /^(\d+)\s*=\s*(.+)$/.exec(value);
      const hex = m && normalizeHex(m[2]);
      const idx = m ? Number(m[1]) : -1;
      if (hex && idx >= 0 && idx <= 15) p.ansi[idx] = hex;
      continue;
    }
    const hex = normalizeHex(value);
    if (!hex) continue;
    if (key === 'background') p.background = hex;
    else if (key === 'foreground') p.foreground = hex;
    else if (key === 'cursor-color') p.cursor = hex;
    else if (key === 'cursor-text') p.cursorText = hex;
    else if (key === 'selection-background') p.selectionBackground = hex;
    else if (key === 'selection-foreground') p.selectionForeground = hex;
  }
  return p;
}

function plistColor(xml: string, name: string): string | undefined {
  const re = new RegExp(`<key>${name}</key>\\s*<dict>([\\s\\S]*?)</dict>`);
  const dict = re.exec(xml)?.[1];
  if (!dict) return undefined;
  const channel = (c: string): number | undefined => {
    const m = new RegExp(`<key>${c} Component</key>\\s*<real>([^<]+)</real>`).exec(dict);
    const n = m ? Number(m[1]) : NaN;
    return Number.isFinite(n) ? Math.min(255, Math.max(0, Math.round(n * 255))) : undefined;
  };
  const [r, g, b] = [channel('Red'), channel('Green'), channel('Blue')];
  if (r === undefined || g === undefined || b === undefined) return undefined;
  return '#' + [r, g, b].map((v) => v.toString(16).padStart(2, '0')).join('');
}

export function parseItermColors(xml: string): TerminalPalette {
  const p: TerminalPalette = {
    ansi: {},
    background: plistColor(xml, 'Background Color'),
    foreground: plistColor(xml, 'Foreground Color'),
    cursor: plistColor(xml, 'Cursor Color'),
    cursorText: plistColor(xml, 'Cursor Text Color'),
    selectionBackground: plistColor(xml, 'Selection Color'),
    selectionForeground: plistColor(xml, 'Selected Text Color')
  };
  for (let i = 0; i < 16; i++) {
    const c = plistColor(xml, `Ansi ${i} Color`);
    if (c) p.ansi[i] = c;
  }
  return p;
}

/** Pick the parser from the content: a plist starts with XML, a Ghostty file does not. */
export function parseThemeText(text: string): TerminalPalette {
  return /<plist|<\?xml/.test(text) ? parseItermColors(text) : parseGhostty(text);
}

/** True when the palette carries enough to be a scheme (a background and some colours). */
export function isUsablePalette(p: TerminalPalette): boolean {
  return !!p.background && (!!p.foreground || Object.keys(p.ansi).length >= 8);
}

/** Relative luminance, 0 (black) to 1 (white). */
export function luminance(hex: string): number {
  const c = [1, 3, 5].map((i) => {
    const v = parseInt(hex.slice(i, i + 2), 16) / 255;
    return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
  });
  return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2];
}

/** WCAG contrast of two opaque colours, 1 to 21. */
export function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

/** An ink that reads on a selection: the best of the scheme's `own` colours, or black or white where none of them does. */
export function selectionInk(on: string, own: readonly string[]): string {
  const best = (inks: readonly string[]) => inks.reduce((a, b) => (contrast(b, on) > contrast(a, on) ? b : a));
  const ink = best(own);
  return contrast(ink, on) >= 4.5 ? ink : best(['#000000', '#ffffff']);
}

const ANSI_SLOTS = [
  'ansi-black', 'ansi-red', 'ansi-green', 'ansi-yellow', 'ansi-blue', 'ansi-magenta', 'ansi-cyan', 'ansi-white',
  'ansi-bright-black', 'ansi-bright-red', 'ansi-bright-green', 'ansi-bright-yellow',
  'ansi-bright-blue', 'ansi-bright-magenta', 'ansi-bright-cyan', 'ansi-bright-white'
] as const;

/** Slug for a theme id from a label; prefixed so it can never shadow a shipped id. */
export function customThemeId(label: string): string {
  const slug = label.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40);
  return `custom-${slug || 'theme'}`;
}

export function paletteToTheme(
  palette: TerminalPalette,
  label: string,
  bases: { dark: Theme; light: Theme }
): Theme {
  const appearance = palette.background && luminance(palette.background) > 0.5 ? 'light' : 'dark';
  const base = appearance === 'light' ? bases.light : bases.dark;
  const tokens: TokenMap = { ...base.tokens };
  const set = (slot: keyof TokenMap, v: string | undefined) => {
    if (v) tokens[slot] = v;
  };
  set('term-bg', palette.background);
  set('term-fg', palette.foreground);
  set('term-cursor', palette.cursor ?? palette.foreground);
  set('term-cursor-accent', palette.cursorText ?? palette.background);
  set('term-selection-bg', palette.selectionBackground);
  set('term-selection-fg', palette.selectionForeground);
  if (palette.selectionBackground && !palette.selectionForeground) {
    // The base's ink is made for the base's selection.
    tokens['term-selection-fg'] = selectionInk(palette.selectionBackground, [tokens['term-fg'], tokens['term-bg']]);
  }
  ANSI_SLOTS.forEach((slot, i) => set(slot, palette.ansi[i]));
  return { id: customThemeId(label), label, appearance, tokens };
}
