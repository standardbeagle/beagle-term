/**
 * A desktop's home machine (core-state UI, Decision 3), for the surfaces that name a tile's machine: muted plain
 * text on the home machine, a bordered chip anywhere else. The fact is the daemon's, stored with the desktop
 * (`utils/desktop-home.ts`); this resolves it against the window's live connection keys.
 */
import type { Desktop } from '$lib/types/desktop';
import { processConnectionKey } from './connection.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { desktopHomeKey } from '$lib/utils/desktop-home';

/** The home machine's connection key, or null for a desktop that has never held a terminal. */
export function desktopHomeHostKey(desktop: Pick<Desktop, 'homeHostKey' | 'processes'> | null | undefined): string | null {
  return desktopHomeKey(desktop, processConnectionKey);
}

/** The home machine's label, or null for a desktop with no terminal (then every tile shows its machine as a chip). */
export function desktopHomeHost(desktop: Pick<Desktop, 'homeHostKey' | 'processes'> | null | undefined): string | null {
  const key = desktopHomeHostKey(desktop);
  return key ? hostLabelOf(key) : null;
}
