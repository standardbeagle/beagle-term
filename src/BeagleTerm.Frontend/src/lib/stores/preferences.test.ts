import { describe, it, expect, vi, beforeEach } from 'vitest';

/** One pending `loadUiPrefs` call per key: the test answers it. */
interface PendingLoad {
  keys: readonly string[];
  answer(value: string | null): Promise<void>;
  fail(): Promise<void>;
}

const { mockSend, loads } = vi.hoisted(() => ({
  mockSend: vi.fn(),
  loads: new Map<string, PendingLoad>()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('$lib/stores/ui-prefs', () => ({
  loadUiPrefs: (keys: readonly string[], onValue: (k: string, v: string | null) => void) =>
    new Promise<boolean>((resolve) => {
      loads.set(keys[0], {
        keys,
        async answer(value) { onValue(keys[0], value); resolve(true); await Promise.resolve(); },
        async fail() { resolve(false); await Promise.resolve(); }
      });
    })
}));

import { createPreferenceStore, preferenceStorageKey } from './preferences.svelte';
import type { EnumPreferenceSchema } from '$lib/preferences/schema';

type View = 'last' | 'grid' | 'tiles';
const VIEW: EnumPreferenceSchema<View> = {
  id: 'w.view', section: 'Widget', title: 'View', description: 'How it looks.', type: 'enum', default: 'last',
  values: [{ value: 'last' }, { value: 'grid' }, { value: 'tiles' }]
};

function sets(): { key: string; value: string }[] {
  return mockSend.mock.calls.filter(([t]) => t === 'ui:pref:set').map(([, p]) => p);
}

beforeEach(() => {
  mockSend.mockClear();
  loads.clear();
});

describe('preference store: loading', () => {
  it('reads nothing until started, then one key per contributed setting, and later contributions at once', () => {
    const store = createPreferenceStore();
    store.contribute(VIEW);
    expect(loads.size).toBe(0);

    store.ensureLoaded();
    store.ensureLoaded();
    expect([...loads.keys()]).toEqual([preferenceStorageKey('w.view')]);

    store.contribute({ id: 'w.flag', section: 'Widget', title: 'Flag', description: '', type: 'boolean', default: false });
    expect(loads.has('pref.w.flag')).toBe(true);
  });

  it('applies a valid stored value and marks it modified', async () => {
    const store = createPreferenceStore();
    const view = store.contribute(VIEW);
    store.ensureLoaded();
    await loads.get('pref.w.view')!.answer('"grid"');
    expect(view.value).toBe('grid');
    expect(view.modified).toBe(true);
    expect(store.isModified('w.view')).toBe(true);
    expect(store.get('w.view')).toBe('grid');
  });

  it('reads an invalid or default-equal stored value as the default, unmodified', async () => {
    const store = createPreferenceStore();
    const view = store.contribute(VIEW);
    store.ensureLoaded();
    await loads.get('pref.w.view')!.answer('"columns-of-doom"');
    expect(view.value).toBe('last');
    expect(view.modified).toBe(false);

    const other = createPreferenceStore();
    const again = other.contribute(VIEW);
    loads.clear();
    other.ensureLoaded();
    await loads.get('pref.w.view')!.answer('"last"');
    expect(again.modified).toBe(false);
  });
});

describe('preference store: the load gate', () => {
  it('never writes before the stored value answers; a change made meanwhile wins and is written once', async () => {
    const store = createPreferenceStore();
    const view = store.contribute(VIEW);
    store.ensureLoaded();

    expect(view.set('tiles')).toBe(true);
    expect(view.value).toBe('tiles');
    expect(sets()).toEqual([]);

    // The stored value arrives late: the user's choice is not overwritten by it.
    await loads.get('pref.w.view')!.answer('"grid"');
    expect(view.value).toBe('tiles');
    expect(sets()).toEqual([{ key: 'pref.w.view', value: '"tiles"' }]);
  });

  it('a value edited as a whole is written only over one that was read, and a refusal reads it again', async () => {
    const store = createPreferenceStore();
    store.contribute(VIEW);
    expect(store.mayReplace('w.view')).toBe(true); // nothing is persisted here at all
    store.ensureLoaded();
    expect(store.mayReplace('w.view')).toBe(false);
    const first = loads.get('pref.w.view')!;
    await first.fail();
    expect(store.isLoaded('w.view')).toBe(true);
    expect(store.mayReplace('w.view')).toBe(false);
    expect(loads.get('pref.w.view')).not.toBe(first);
    await loads.get('pref.w.view')!.answer('"grid"');
    expect(store.mayReplace('w.view')).toBe(true);
    expect(store.get('w.view')).toBe('grid');
  });

  it('a failed read still opens the gate, keeping the default', async () => {
    const store = createPreferenceStore();
    const view = store.contribute(VIEW);
    store.ensureLoaded();
    await loads.get('pref.w.view')!.fail();
    expect(store.isLoaded('w.view')).toBe(true);
    expect(view.value).toBe('last');

    view.set('grid');
    expect(sets()).toEqual([{ key: 'pref.w.view', value: '"grid"' }]);
  });

  it('holds writes for a store that was never started', () => {
    const store = createPreferenceStore();
    const view = store.contribute(VIEW);
    view.set('grid');
    expect(view.value).toBe('grid');
    expect(sets()).toEqual([]);
  });
});

describe('preference store: set, reset, validation', () => {
  async function loaded() {
    const store = createPreferenceStore();
    const view = store.contribute(VIEW);
    const size = store.contribute({
      id: 'w.size', section: 'Widget', title: 'Size', description: '', type: 'number', default: 10, min: 4, max: 40, integer: true
    });
    store.ensureLoaded();
    await loads.get('pref.w.view')!.answer(null);
    await loads.get('pref.w.size')!.answer(null);
    return { store, view, size };
  }

  it('persists a valid value as JSON', async () => {
    const { view } = await loaded();
    view.set('grid');
    expect(view.value).toBe('grid');
    expect(sets()).toEqual([{ key: 'pref.w.view', value: '"grid"' }]);
  });

  it('refuses an invalid value without changing or writing anything', async () => {
    const { store, view } = await loaded();
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    expect(store.set('w.view', 'nope')).toBe(false);
    expect(store.set('w.unknown', 'x')).toBe(false);
    expect(view.value).toBe('last');
    expect(sets()).toEqual([]);
    warn.mockRestore();
  });

  it('clamps numbers into range', async () => {
    const { size } = await loaded();
    size.set(400);
    expect(size.value).toBe(40);
    expect(sets()).toEqual([{ key: 'pref.w.size', value: '40' }]);
  });

  it('reset returns to the default and writes "not set"', async () => {
    const { view } = await loaded();
    view.set('grid');
    view.reset();
    expect(view.value).toBe('last');
    expect(view.modified).toBe(false);
    expect(sets().at(-1)).toEqual({ key: 'pref.w.view', value: '' });
  });

  it('setting the default value is a reset, so "modified" means "differs from the default"', async () => {
    const { view } = await loaded();
    view.set('grid');
    view.set('last');
    expect(view.modified).toBe(false);
    expect(sets().at(-1)).toEqual({ key: 'pref.w.view', value: '' });
  });

  it('lists every contribution once, a re-contribution replacing its schema', () => {
    const store = createPreferenceStore();
    store.contribute(VIEW);
    store.contribute({ ...VIEW, title: 'View (renamed)' });
    expect(store.schemas.map((s) => s.title)).toEqual(['View (renamed)']);
  });
});
