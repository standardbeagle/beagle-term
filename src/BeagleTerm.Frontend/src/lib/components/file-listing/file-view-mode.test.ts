import { describe, it, expect, vi, beforeEach } from 'vitest';

const { mockSend } = vi.hoisted(() => ({ mockSend: vi.fn() }));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));
// Stored values never answer: these tests are about resolution, not persistence.
vi.mock('$lib/stores/ui-prefs', () => ({ loadUiPrefs: () => new Promise<boolean>(() => {}) }));

import { preferences } from '$lib/stores/preferences.svelte';
import {
  ListingViewMode, fileListingDefaultView, fileViewModeStore, resetListingModesForTests,
  resolveDefaultViewMode, resolveListingMode
} from './file-view-mode.svelte';

/** A listing as FileListing builds it: constructed, then attached on mount. */
function mount(key?: string): ListingViewMode {
  const listing = new ListingViewMode(() => key);
  listing.attach();
  return listing;
}

beforeEach(() => {
  mockSend.mockClear();
  preferences.resetForTests();
  fileViewModeStore.resetForTests('long');
  resetListingModesForTests();
});

describe('fileListing.defaultView', () => {
  it('is contributed to the registry with "last" as its default', () => {
    const schema = preferences.schema('fileListing.defaultView');
    expect(schema?.type).toBe('enum');
    expect(schema?.default).toBe('last');
    expect(schema?.section).toBe('File listing (ls)');
    expect(schema?.type === 'enum' && schema.values.map((v) => v.value))
      .toEqual(['last', 'auto', 'long', 'grid', 'tree', 'columns', 'tiles']);
  });

  it('resolves: last → the last pick, auto → the device default, a mode → itself', () => {
    expect(resolveDefaultViewMode('last', 'grid', 'tiles')).toBe('grid');
    expect(resolveDefaultViewMode('auto', 'grid', 'tiles')).toBe('tiles');
    expect(resolveDefaultViewMode('columns', 'grid', 'tiles')).toBe('columns');
  });

  it('an explicit listing mode beats the default', () => {
    fileListingDefaultView.set('tree');
    expect(resolveListingMode()).toBe('tree');
    expect(resolveListingMode('grid')).toBe('grid');
  });

  it('auto is the long listing on a device with a fine pointer (no matchMedia here)', () => {
    fileViewModeStore.resetForTests('grid');
    fileListingDefaultView.set('auto');
    expect(resolveListingMode()).toBe('long');
  });
});

describe('per-listing mode', () => {
  it('a new listing opens in the mode last picked (the default "last")', () => {
    const first = mount('exec-1:objects:0');
    first.choose('tiles');
    expect(first.current).toBe('tiles');
    expect(mount('exec-2:objects:0').current).toBe('tiles');
  });

  it('choosing in one listing does not rearrange the others already shown', () => {
    const a = mount('exec-1:objects:0');
    const b = mount('exec-2:objects:0');
    const c = mount(); // no view key: keeps its mode in the component
    expect([a.current, b.current, c.current]).toEqual(['long', 'long', 'long']);

    a.choose('grid');
    expect(a.current).toBe('grid');
    expect(b.current).toBe('long');
    expect(c.current).toBe('long');
    expect(fileViewModeStore.mode).toBe('grid');
  });

  it('keeps a keyed listing\'s own mode across a rebuild (desktop switch)', () => {
    mount('exec-1:objects:0').choose('columns');
    mount('exec-9:objects:0').choose('long');
    const rebuilt = mount('exec-1:objects:0');
    expect(rebuilt.explicit).toBe('columns');
    expect(rebuilt.current).toBe('columns');
  });

  it('with a concrete default, listings that never chose follow it, even after another listing picks', () => {
    fileListingDefaultView.set('tree');
    const a = mount('exec-1:objects:0');
    const b = mount('exec-2:objects:0');
    a.choose('grid');
    expect(a.current).toBe('grid');
    expect(b.current).toBe('tree');
    expect(mount('exec-3:objects:0').current).toBe('tree');

    // Changing the setting moves listings that never chose; a chosen one stays.
    fileListingDefaultView.set('tiles');
    expect(b.current).toBe('tiles');
    expect(a.current).toBe('grid');
  });

  it('still records the last pick under a concrete default, for when the setting goes back to "last"', () => {
    fileListingDefaultView.set('tree');
    mount('exec-1:objects:0').choose('grid');
    fileListingDefaultView.reset();
    expect(mount('exec-2:objects:0').current).toBe('grid');
  });
});
