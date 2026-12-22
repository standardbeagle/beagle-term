/**
 * Themes the user imported (Ghostty / iTerm2). They live in this browser profile's localStorage and
 * are registered into `THEMES` at module load, before settings restore the chosen appearance, so a
 * stored choice of an imported theme resolves instead of being ignored as unknown.
 */
import { THEMES, type Theme } from './registry';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';
import { THEME_SLOTS } from './slots';
import { contrast, isUsablePalette, normalizeHex, paletteToTheme, parseThemeText, selectionInk } from './theme-import';

const KEY = 'beagle.themes.custom';
/** A real scheme file is a few KB; this only stops a mis-picked file being parsed whole. */
export const MAX_THEME_CHARS = 256 * 1024;

function isTheme(t: unknown): t is Theme {
  if (!t || typeof t !== 'object') return false;
  const x = t as Theme;
  return (
    typeof x.id === 'string' && x.id.startsWith('custom-') && typeof x.label === 'string' &&
    (x.appearance === 'dark' || x.appearance === 'light') &&
    !!x.tokens && THEME_SLOTS.every((s) => typeof x.tokens[s] === 'string')
  );
}

/**
 * A theme imported before a slot existed lacks it, and `isTheme` would then drop the whole theme on
 * load. The import itself builds on the base theme of its appearance (`paletteToTheme`), so a slot it
 * never had takes the value it would have been given then.
 */
function withNewSlots(t: unknown): unknown {
  if (!t || typeof t !== 'object') return t;
  const x = t as Partial<Theme>;
  if (!x.tokens || typeof x.tokens !== 'object') return t;
  const base = x.appearance === 'light' ? lightTheme : x.appearance === 'dark' ? darkTheme : null;
  if (!base) return t;
  return { ...x, tokens: withReadableSelection({ ...base.tokens, ...x.tokens }, base) };
}

/**
 * A scheme that named only its selection's background was given the base theme's ink with it, made for another
 * background. Such a pair, where it cannot be read, gets the ink an import gives it now; an ink the scheme chose stays.
 */
function withReadableSelection(tokens: Theme['tokens'], base: Theme): Theme['tokens'] {
  const [on, ink, fg, bg] = [tokens['term-selection-bg'], tokens['term-selection-fg'], tokens['term-fg'], tokens['term-bg']]
    .map((c) => (typeof c === 'string' ? normalizeHex(c) : undefined));
  if (!on || !ink || !fg || !bg || ink !== base.tokens['term-selection-fg'] || contrast(ink, on) >= 4.5) return tokens;
  return { ...tokens, 'term-selection-fg': selectionInk(on, [fg, bg]) };
}

function stored(): Theme[] {
  try {
    const parsed = JSON.parse(globalThis.localStorage?.getItem(KEY) ?? '[]');
    return Array.isArray(parsed) ? parsed.map(withNewSlots).filter(isTheme) : [];
  } catch {
    return [];
  }
}

function persist(): void {
  try {
    globalThis.localStorage?.setItem(KEY, JSON.stringify(THEMES.filter((t) => t.id.startsWith('custom-'))));
  } catch {
    /* storage unavailable: the theme still works for this session */
  }
}

function register(theme: Theme): void {
  const at = THEMES.findIndex((t) => t.id === theme.id);
  if (at >= 0) THEMES[at] = theme;
  else THEMES.push(theme);
}

for (const t of stored()) register(t);

/** Import scheme text under `label`. Returns the registered theme, or a reason it could not be read. */
export function importThemeText(text: string, label: string): { theme: Theme } | { error: string } {
  const name = label.trim();
  if (!name) return { error: 'Give the theme a name.' };
  if (text.length > MAX_THEME_CHARS) return { error: 'That file is too large to be a colour scheme.' };
  const palette = parseThemeText(text);
  if (!isUsablePalette(palette)) {
    return { error: 'No colour scheme found. Expected a Ghostty theme file or an iTerm2 .itermcolors file.' };
  }
  const made = paletteToTheme(palette, name, { dark: darkTheme, light: lightTheme });
  // Re-importing the same name updates it; a different name that slugs the same must not overwrite it.
  let id = made.id;
  for (let n = 2; THEMES.some((t) => t.id === id && t.label !== name); n++) id = `${made.id}-${n}`;
  const theme = { ...made, id };
  register(theme);
  persist();
  return { theme };
}

/** Put back a theme `removeCustomTheme` took out (Settings' Undo). Only imported themes. */
export function restoreCustomTheme(theme: Theme): void {
  if (!isTheme(theme)) return;
  register(theme);
  persist();
}

export function removeCustomTheme(id: string): void {
  const at = THEMES.findIndex((t) => t.id === id && id.startsWith('custom-'));
  if (at >= 0) THEMES.splice(at, 1);
  persist();
}
