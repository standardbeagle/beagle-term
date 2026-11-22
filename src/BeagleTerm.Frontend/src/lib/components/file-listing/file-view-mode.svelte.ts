/**
 * How file listings render.
 *
 * Three layers, most specific first:
 *   1. the mode THIS listing was switched to with its own toolbar (`ListingViewMode`), kept per
 *      listing (execution + output group) for the life of the page, so a desktop switch, which
 *      rebuilds the component, keeps it;
 *   2. the user's `fileListing.defaultView` setting (Settings → Commands & widgets);
 *   3. under its default, `last`: the mode last picked in any listing (`fileViewModeStore`,
 *      persisted through `ui:pref` as `fileListing.mode`), which is how listings behaved before
 *      the setting existed.
 *
 * The modes borrow from the terminal file navigators people already know:
 *   long    — `ls -l` / `eza -l`: one row per entry, name and actions first, metadata at the edge
 *   grid    — `ls` / `eza --grid`: names only, flowed across columns
 *   tree    — `tree` / `eza -T`: the listing as a tree with guides, folders expand in place
 *   columns — ranger / lf / nnn: Miller columns, a folder opens into the next column
 *   tiles   — large targets for touch screens and tablets: tap to open, ⋯ for actions
 */
import { send } from '$lib/stores/messages';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import { contributePreference, preferences } from '$lib/stores/preferences.svelte';
import type { EnumPreferenceSchema } from '$lib/preferences/schema';
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';

export type FileViewMode = 'long' | 'grid' | 'tree' | 'columns' | 'tiles';

export interface FileViewModeInfo {
  mode: FileViewMode;
  label: string;
  /** What it is modelled on — shown as the button's tooltip. */
  title: string;
}

export const FILE_VIEW_MODES: readonly FileViewModeInfo[] = [
  { mode: 'long', label: 'long', title: 'Long listing — like ls -l / eza -l' },
  { mode: 'grid', label: 'grid', title: 'Names in a grid — like ls / eza --grid' },
  { mode: 'tree', label: 'tree', title: 'Tree — like tree / eza --tree' },
  { mode: 'columns', label: 'cols', title: 'Miller columns — like ranger / lf / nnn' },
  { mode: 'tiles', label: 'tiles', title: 'Large tiles for touch screens and tablets' }
];

const KEY = 'fileListing.mode';

export function isFileViewMode(v: unknown): v is FileViewMode {
  return v === 'long' || v === 'grid' || v === 'tree' || v === 'columns' || v === 'tiles';
}

/** A touch-first device (no fine pointer at all) starts in tiles; everything else in long. */
export function defaultFileViewMode(): FileViewMode {
  try {
    if (typeof matchMedia === 'function' && matchMedia('(pointer: coarse)').matches && !matchMedia('(any-pointer: fine)').matches) {
      return 'tiles';
    }
  } catch { /* no media queries: the desktop default */ }
  return 'long';
}

function createFileViewModeStore() {
  let mode = $state<FileViewMode>(defaultFileViewMode());
  /** Persistence waits for the stored value, so the default never overwrites it. */
  let loaded = false;
  let loading: Promise<void> | null = null;
  /** The user picked a mode before the stored one arrived: theirs wins. */
  let chosen = false;

  function ensureLoaded(): Promise<void> {
    // The default-view setting is read through the preference registry; a listing can mount
    // before App has started it (and in a component test, App never does).
    preferences.ensureLoaded();
    if (loading) return loading;
    const lifetime = new AbortController();
    loading = loadUiPrefs([KEY], (_key, value) => {
      if (!chosen && isFileViewMode(value)) {
        mode = value;
        flushSync();
      }
    }, { signal: lifetime.signal, label: 'file-view-mode' }).then(() => {
      loaded = true;
      if (chosen) send('ui:pref:set', { key: KEY, value: mode });
    });
    return loading;
  }

  function set(next: FileViewMode): void {
    if (!isFileViewMode(next)) return;
    chosen = true;
    if (next === mode) return;
    mode = next;
    flushSync();
    if (loaded) send('ui:pref:set', { key: KEY, value: next });
  }

  return {
    get mode() { return mode; },
    set,
    ensureLoaded,
    /** Tests only: back to a fresh store. */
    resetForTests(next: FileViewMode = 'long') {
      mode = next; loaded = false; loading = null; chosen = false;
    }
  };
}

export const fileViewModeStore = createFileViewModeStore();

/** `fileListing.defaultView`: a concrete mode, or one of two rules for choosing it. */
export type FileViewDefault = 'last' | 'auto' | FileViewMode;

const DEFAULT_VIEW_SCHEMA: EnumPreferenceSchema<FileViewDefault> = {
  id: 'fileListing.defaultView',
  section: 'File listing (ls)',
  title: 'Default view',
  description:
    'The view a new file listing (ls, Get-ChildItem, find) opens in. Switching the view of one ' +
    'listing with its toolbar changes only that listing.',
  type: 'enum',
  default: 'last',
  values: [
    { value: 'last', label: 'Last used', description: 'The view you last picked in any listing.' },
    { value: 'auto', label: 'Automatic', description: 'Large tiles on a touch-only device, otherwise the long listing.' },
    ...FILE_VIEW_MODES.map((m) => ({ value: m.mode, label: m.label, description: m.title }))
  ]
};

export const fileListingDefaultView = contributePreference(DEFAULT_VIEW_SCHEMA);

/** The mode a listing with no mode of its own opens in. Pure: the caller supplies the inputs. */
export function resolveDefaultViewMode(
  setting: FileViewDefault, lastPicked: FileViewMode, deviceDefault: FileViewMode
): FileViewMode {
  if (setting === 'last') return lastPicked;
  if (setting === 'auto') return deviceDefault;
  return setting;
}

/** A listing's mode: its own if it chose one, else the resolved default. Reactive. */
export function resolveListingMode(explicit?: FileViewMode): FileViewMode {
  return explicit ?? resolveDefaultViewMode(fileListingDefaultView.value, fileViewModeStore.mode, defaultFileViewMode());
}

/**
 * Per-listing modes, keyed by the listing's view key. `null` = a listing that has been shown but
 * never chose (it follows the default). Module state rather than component state, because a
 * desktop switch destroys and rebuilds every listing on it. Bounded: the oldest keys go first.
 */
const MAX_REMEMBERED_LISTINGS = 500;
const listingModes = new SvelteMap<string, FileViewMode | null>();
/** Mounted listings with no view key — they can only keep a mode in the component. */
const unkeyed = new Set<ListingViewMode>();

function remember(key: string, mode: FileViewMode | null): void {
  listingModes.set(key, mode);
  while (listingModes.size > MAX_REMEMBERED_LISTINGS) {
    const oldest = listingModes.keys().next().value;
    if (oldest === undefined) break;
    listingModes.delete(oldest);
  }
}

/**
 * One listing's view mode. `current` is what it shows; `choose` is its toolbar.
 *
 * Choosing changes this listing, and records the choice as "last picked". Under the `last`
 * default that would move every listing still following the default, so before it does, each
 * listing already shown is pinned to the mode it is showing: picking `grid` in one listing never
 * rearranges the others on screen, and only listings opened afterwards start in `grid`.
 */
export class ListingViewMode {
  #key: () => string | undefined;
  #local = $state<FileViewMode | undefined>(undefined);

  constructor(key: () => string | undefined) {
    this.#key = key;
  }

  /** The mode this listing chose, if it has. */
  get explicit(): FileViewMode | undefined {
    const key = this.#key();
    return key ? (listingModes.get(key) ?? undefined) : this.#local;
  }

  get current(): FileViewMode {
    return resolveListingMode(this.explicit);
  }

  choose(mode: FileViewMode): void {
    if (!isFileViewMode(mode)) return;
    if (fileListingDefaultView.value === 'last' && mode !== fileViewModeStore.mode) {
      const shown = resolveListingMode();
      for (const [key, chosen] of listingModes) if (chosen === null) listingModes.set(key, shown);
      for (const other of unkeyed) if (other !== this && other.#local === undefined) other.#local = shown;
    }
    this.#pin(mode);
    fileViewModeStore.set(mode);
  }

  /** Register as shown (from onMount); returns the unregister. */
  attach(): () => void {
    const key = this.#key();
    if (key) {
      if (!listingModes.has(key)) remember(key, null);
      return () => {};
    }
    unkeyed.add(this);
    return () => { unkeyed.delete(this); };
  }

  #pin(mode: FileViewMode): void {
    const key = this.#key();
    if (key) remember(key, mode);
    else this.#local = mode;
  }
}

/** Tests only. */
export function resetListingModesForTests(): void {
  listingModes.clear();
  unkeyed.clear();
}
