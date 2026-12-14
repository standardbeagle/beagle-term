import { describe, it, expect } from 'vitest';
import { THEME_SLOTS } from './slots';
import { THEMES, themeByAppearance, themeById } from './registry';
import { tokensToXterm } from './theme.svelte';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';

describe('theme registry', () => {
  it('every theme defines every slot, no extras', () => {
    for (const theme of THEMES) {
      const keys = Object.keys(theme.tokens).sort();
      const slots = [...THEME_SLOTS].sort();
      expect(keys, `theme "${theme.id}" slot set`).toEqual(slots);
    }
  });

  it('follows the system to the brand defaults, and keeps the old palette as Classic', () => {
    expect(themeByAppearance('dark')).toBe(darkTheme);
    expect(themeByAppearance('light')).toBe(lightTheme);
    expect(THEMES.map((t) => t.id)).toEqual(expect.arrayContaining(['classic-dark', 'classic-light']));
    expect(themeById('classic-dark')?.tokens.accent).toBe('#569cd6');
    expect(darkTheme.tokens.accent).toBe('#4dff2e');
  });
});

describe('tokensToXterm', () => {
  it('maps all 16 ANSI + chrome colors', () => {
    const t = tokensToXterm(darkTheme.tokens);
    expect(t.background).toBe('#1e1e1e');
    expect(t.foreground).toBe('#d4d4d4');
    expect(t.brightWhite).toBe('#ffffff');
    for (const v of Object.values(t)) expect(v).toBeTypeOf('string');
  });
});
