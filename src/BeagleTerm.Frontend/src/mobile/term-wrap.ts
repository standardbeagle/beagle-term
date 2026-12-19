/**
 * Whether the phone wraps a terminal's lines (`screen-layout.ts`): this device's choice, remembered here, never on
 * the host — another phone has another screen. Wrapping is the default; the exact grid is one tap away, and a
 * program on the alternate screen (a full-screen TUI) is always drawn as the grid, since its layout is the grid.
 */
export const WRAP_STORAGE_KEY = 'beagle.mobile.terminalWrap';

/** The text size the wrap view starts at when this device has not chosen one (the grid's default is "fit"). */
export const WRAP_DEFAULT_FONT_PX = 13;

type KV = Pick<Storage, 'getItem' | 'setItem'>;

function storage(): KV | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

/** This device's choice: true (wrap) unless it chose the grid. */
export function loadWrap(store: KV | null = storage()): boolean {
  try {
    return store?.getItem(WRAP_STORAGE_KEY) !== 'grid';
  } catch {
    return true;
  }
}

export function saveWrap(wrap: boolean, store: KV | null = storage()): void {
  try {
    store?.setItem(WRAP_STORAGE_KEY, wrap ? 'wrap' : 'grid');
  } catch {
    // A locked store: the choice applies now and is not remembered.
  }
}

/** What is drawn: the wrap view when chosen, except over the alternate screen. */
export function wrapsNow(chosen: boolean, alt: boolean): boolean {
  return chosen && !alt;
}
