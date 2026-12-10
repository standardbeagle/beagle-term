import { describe, it, expect, vi } from 'vitest';
import { appHits } from './app-search';

// Settings and the ways of leaving the window are reachable from Go to (Ctrl+Alt+G), the palette.
describe('appHits', () => {
  const actions = () => ({ openSettings: vi.fn(), power: vi.fn() });

  it('finds Settings by its name and its synonyms, and opens it', () => {
    const a = actions();
    for (const q of ['sett', 'preferences', 'options']) {
      const hit = appHits(q, a).find((h) => h.key === 'settings');
      expect(hit, q).toBeDefined();
      expect(hit!.subtitle).toBe('Ctrl+,');
    }
    const hit = appHits('settings', a).find((h) => h.key === 'settings')!;
    (hit.activate as { run(): void }).run();
    expect(a.openSettings).toHaveBeenCalledTimes(1);
  });

  it('finds the power acts by what people call them, each with its one-line description', () => {
    const a = actions();
    const quit = appHits('quit', a).map((h) => h.key);
    expect(quit).toEqual(expect.arrayContaining(['exit', 'close-all']));
    expect(appHits('reload', a).map((h) => h.key)).toContain('reload');
    const closeAll = appHits('close all', a).find((h) => h.key === 'close-all')!;
    expect(closeAll.title).toBe('Close all…');
    expect(closeAll.subtitle).toMatch(/stop every session/);
    (closeAll.activate as { run(): void }).run();
    expect(a.power).toHaveBeenCalledWith('close-all');
  });

  it('says nothing for an unrelated query', () => {
    expect(appHits('git status', actions())).toEqual([]);
  });
});
