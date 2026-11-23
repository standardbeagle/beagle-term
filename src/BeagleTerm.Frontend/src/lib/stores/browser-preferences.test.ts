import { describe, it, expect, vi } from 'vitest';

const { mockSend } = vi.hoisted(() => ({ mockSend: vi.fn() }));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

// Stored values never answer here: the setting reads as its default until the user changes it.
vi.mock('$lib/stores/ui-prefs', () => ({ loadUiPrefs: () => new Promise<boolean>(() => {}) }));

import { browserOpenPagesIn, defaultOpenTarget, OPEN_TARGET_CHOICES } from './browser-preferences.svelte';
import { preferences } from './preferences.svelte';

describe('browser.openPagesIn', () => {
  it('defaults to the system browser, which is what every route did before the setting', () => {
    expect(browserOpenPagesIn.schema.default).toBe('system');
    expect(defaultOpenTarget()).toBe('system');
  });

  it('offers exactly the two places a page can open, and is listed with the contributed settings', () => {
    expect(OPEN_TARGET_CHOICES.map((c) => c.value)).toEqual(['system', 'panel']);
    expect(preferences.schema('browser.openPagesIn')).toBeDefined();
  });

  it('a change is read by the next open, and anything that is not a target is refused', () => {
    expect(browserOpenPagesIn.set('panel')).toBe(true);
    expect(defaultOpenTarget()).toBe('panel');
    expect(browserOpenPagesIn.set('tab' as never)).toBe(false);
    expect(defaultOpenTarget()).toBe('panel');
    browserOpenPagesIn.reset();
    expect(defaultOpenTarget()).toBe('system');
  });
});
