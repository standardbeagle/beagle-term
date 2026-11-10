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
