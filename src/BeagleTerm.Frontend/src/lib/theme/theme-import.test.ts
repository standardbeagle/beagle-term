import { describe, expect, it } from 'vitest';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';
import { THEME_SLOTS } from './slots';
import {
  contrast, customThemeId, isUsablePalette, normalizeHex, paletteToTheme, parseGhostty, parseItermColors, parseThemeText
} from './theme-import';

const GHOSTTY = `
# comment
background = 282c34
foreground = #abb2bf
cursor-color = 528bff
selection-background = 3e4451
palette = 0=#1e2127
palette = 1=#e06c75
palette = 15=#ffffff
palette = 99=#123456
font-size = 12
`;

const color = (r: number, g: number, b: number) =>
  `<dict><key>Blue Component</key><real>${b}</real><key>Green Component</key><real>${g}</real><key>Red Component</key><real>${r}</real></dict>`;
const ITERM = `<?xml version="1.0"?><plist version="1.0"><dict>
<key>Background Color</key>${color(1, 1, 1)}
<key>Foreground Color</key>${color(0, 0, 0)}
<key>Ansi 1 Color</key>${color(1, 0, 0)}
</dict></plist>`;

describe('theme import', () => {
  it('normalizes hex with or without a hash and rejects the rest', () => {
    expect(normalizeHex('ABB2BF')).toBe('#abb2bf');
    expect(normalizeHex('#abb2bf')).toBe('#abb2bf');
    expect(normalizeHex('red')).toBeUndefined();
    expect(normalizeHex('#abc')).toBeUndefined();
  });

  it('reads a Ghostty file: named colours, palette entries 0-15 only, ignoring everything else', () => {
    const p = parseGhostty(GHOSTTY);
    expect(p).toMatchObject({ background: '#282c34', foreground: '#abb2bf', cursor: '#528bff', selectionBackground: '#3e4451' });
    expect(p.ansi).toEqual({ 0: '#1e2127', 1: '#e06c75', 15: '#ffffff' });
  });

  it('reads an iTerm2 plist, scaling 0-1 components to hex', () => {
    const p = parseItermColors(ITERM);
    expect(p.background).toBe('#ffffff');
    expect(p.foreground).toBe('#000000');
    expect(p.ansi[1]).toBe('#ff0000');
  });

  it('detects the format from the text', () => {
    expect(parseThemeText(ITERM).background).toBe('#ffffff');
    expect(parseThemeText(GHOSTTY).background).toBe('#282c34');
  });

  it('calls a palette usable only with a background and a foreground or most of the ANSI colours', () => {
    expect(isUsablePalette(parseGhostty(GHOSTTY))).toBe(true);
    expect(isUsablePalette(parseGhostty('font-size = 12'))).toBe(false);
    expect(isUsablePalette({ background: '#000000', ansi: {} })).toBe(false);
  });

  it('builds a complete theme on the dark base for a dark scheme and the light base for a light one', () => {
    const dark = paletteToTheme(parseGhostty(GHOSTTY), 'One Dark', { dark: darkTheme, light: lightTheme });
    expect(dark).toMatchObject({ id: 'custom-one-dark', label: 'One Dark', appearance: 'dark' });
    expect(dark.tokens['term-bg']).toBe('#282c34');
    expect(dark.tokens['ansi-red']).toBe('#e06c75');
    expect(dark.tokens['ansi-green']).toBe(darkTheme.tokens['ansi-green']); // not named: keeps the base
    expect(dark.tokens['surface-base']).toBe(darkTheme.tokens['surface-base']);
    for (const slot of THEME_SLOTS) expect(typeof dark.tokens[slot]).toBe('string');
    const light = paletteToTheme(parseItermColors(ITERM), 'Paper', { dark: darkTheme, light: lightTheme });
    expect(light.appearance).toBe('light');
    expect(light.tokens['surface-base']).toBe(lightTheme.tokens['surface-base']);
  });

  it('gives a scheme that names only its selection background an ink that reads on it', () => {
    const themed = (extra: string) => paletteToTheme(parseGhostty(GHOSTTY + extra), 'x', { dark: darkTheme, light: lightTheme }).tokens;
    expect(themed('')['term-selection-fg']).toBe('#abb2bf');
    expect(contrast(themed('')['term-selection-fg'], '#3e4451')).toBeGreaterThanOrEqual(4.5);
    expect(themed('selection-background = d0d0d0\n')['term-selection-fg']).toBe('#282c34');
    // Neither the scheme's text nor its background reads on a mid grey.
    expect(themed('selection-background = 777777\n')['term-selection-fg']).toBe('#000000');
    expect(themed('selection-foreground = 112233\n')['term-selection-fg']).toBe('#112233');
  });

  it('keeps imported ids clear of the shipped ones', () => {
    expect(customThemeId('Dark')).toBe('custom-dark');
    expect(customThemeId('  !!  ')).toBe('custom-theme');
  });
});
