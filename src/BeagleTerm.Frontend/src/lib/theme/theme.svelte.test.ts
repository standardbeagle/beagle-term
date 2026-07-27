import { describe, it, expect } from 'vitest';
import { THEME_SLOTS } from './slots';
import { THEMES } from './registry';
import { tokensToXterm } from './theme.svelte';
import { darkTheme } from './themes/dark';

describe('theme registry', () => {
  it('every theme defines every slot, no extras', () => {
    for (const theme of THEMES) {
      const keys = Object.keys(theme.tokens).sort();
      const slots = [...THEME_SLOTS].sort();
      expect(keys, `theme "${theme.id}" slot set`).toEqual(slots);
    }
  });

  it('has exactly one theme per appearance', () => {
    expect(THEMES.filter((t) => t.appearance === 'dark')).toHaveLength(1);
    expect(THEMES.filter((t) => t.appearance === 'light')).toHaveLength(1);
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
