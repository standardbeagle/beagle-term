/**
 * How file listings render. One preference for every listing, persisted through `ui:pref` so a
 * reload (and a desktop switch, which rebuilds the components) keeps it.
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
import { flushSync } from 'svelte';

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
