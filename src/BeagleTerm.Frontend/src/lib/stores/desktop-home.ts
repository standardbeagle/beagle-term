/**
 * A desktop's home machine (core-state UI, Decision 3): the host of its first terminal. A tile on the home machine names
 * it in plain muted text; a tile anywhere else gets a bordered chip — the chip is what draws the eye.
 *
 * Derived from the desktop's process list (its first process that runs on a host: a page or a file view has none), so
 * it is the same answer for every surface. Not yet a stored fact of the desktop row: if its first terminal is closed,
 * the next one's host becomes the home.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { processConnectionKey } from './connection.svelte';
import { hostLabelOf } from '$lib/utils/host-name';

/** The home machine's label, or null for a desktop with no terminal (then every tile shows its machine as a chip). */
export function desktopHomeHost(processes: readonly DesktopProcess[] | undefined | null): string | null {
  const first = processes?.find((p) => p.type !== 'browser' && p.type !== 'viewer');
  return first ? hostLabelOf(processConnectionKey(first)) : null;
}
