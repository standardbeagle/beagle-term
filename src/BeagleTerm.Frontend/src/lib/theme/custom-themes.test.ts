import { describe, expect, it } from 'vitest';
import { THEMES } from './registry';
import { importThemeText, MAX_THEME_CHARS, removeCustomTheme } from './custom-themes';

const GHOSTTY = 'background = #101010\nforeground = #eeeeee\n' +
  Array.from({ length: 16 }, (_, i) => `palette = ${i}=#${(i * 15 + 16).toString(16).padStart(2, '0').repeat(3)}`).join('\n');

describe('importThemeText', () => {
  it('re-importing a name updates it, but a different name with the same slug gets its own id', () => {
    const a = importThemeText(GHOSTTY, 'My Theme');
    const again = importThemeText(GHOSTTY, 'My Theme');
    const b = importThemeText(GHOSTTY, 'my-theme!');
    if (!('theme' in a) || !('theme' in again) || !('theme' in b)) throw new Error('import failed');
    expect(again.theme.id).toBe(a.theme.id);
    expect(b.theme.id).not.toBe(a.theme.id);
    expect(THEMES.filter((t) => t.id === a.theme.id)).toHaveLength(1);
    removeCustomTheme(a.theme.id);
    removeCustomTheme(b.theme.id);
  });
  it('refuses an oversized file without parsing it', () => {
    const r = importThemeText('x'.repeat(MAX_THEME_CHARS + 1), 'big');
    expect(r).toHaveProperty('error');
  });
});

describe('stored custom themes', () => {
  it('a theme saved before a slot existed still loads, with that slot from its base theme', async () => {
    const { vi } = await import('vitest');
    const { darkTheme } = await import('./themes/dark');
    const tokens: Record<string, string> = { ...darkTheme.tokens };
    delete tokens['on-attention'];
    const old = { id: 'custom-older', label: 'Older', appearance: 'dark', tokens };
    // The node environment has no usable localStorage; the module reads globalThis.localStorage.
    const store = new Map<string, string>([['beagle.themes.custom', JSON.stringify([old])]]);
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => store.get(k) ?? null,
      setItem: (k: string, v: string) => void store.set(k, v),
      removeItem: (k: string) => void store.delete(k)
    });
    try {
      vi.resetModules();
      const registry = await import('./registry');
      await import('./custom-themes');
      const loaded = registry.THEMES.find((t) => t.id === 'custom-older');
      expect(loaded?.tokens['on-attention']).toBe(darkTheme.tokens['on-attention']);
    } finally {
      vi.unstubAllGlobals();
      vi.resetModules();
    }
  });
});
