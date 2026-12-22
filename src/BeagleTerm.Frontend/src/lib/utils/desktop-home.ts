/**
 * A desktop's home machine (core-state UI, Decision 3), as the window reads it. The daemon owns the fact
 * (`BeagleTerm.Layout.DesktopHomeHost`): the host of the desktop's FIRST terminal, stored with the desktop when that
 * terminal is added and changed only by the user (`Home machine…` on the desktop's menu). Closing that terminal no
 * longer moves it, so the machine chips on the other tiles never flip.
 *
 * The stored key is the host as the terminal's own row named it — `local`, else the row's source URI — so this maps
 * it to a connection key exactly as an unconnected process's source is mapped (`processConnectionKey`). A daemon from
 * before the fact sends none; the window then falls back to the old derivation (the first terminal now).
 */
import { connectionKeyFromUri } from './connection';

/** The daemon's key for this computer's own host. */
export const HOME_LOCAL = 'local';

/** Whether a process can name a home: anything that runs on a host (a page, a file view or a peeled-out panel runs nowhere of its own). */
export function countsForHome(p: { type?: string }): boolean {
  return p.type !== 'browser' && p.type !== 'viewer' && p.type !== 'panel';
}

/** The home key a process's source would be stored under — the daemon's rule, for an optimistic first add. */
export function homeKeyOfSource(source: { kind?: string; uri?: string } | null | undefined): string {
  return !source || source.kind === 'local' || !source.uri ? HOME_LOCAL : source.uri;
}

/** The connection key a stored home names; null when none is stored. */
export function homeConnectionKey(stored: string | null | undefined): string | null {
  if (!stored) return null;
  if (stored === HOME_LOCAL) return HOME_LOCAL;
  return connectionKeyFromUri(stored) ?? stored;
}

/**
 * The desktop's home as a connection key: the stored fact, else (an older daemon) the first terminal's host as
 * `hostKeyOf` resolves it. Null for a desktop that has never held a terminal: every tile then shows its machine as a
 * chip.
 */
export function desktopHomeKey<P extends { type?: string }>(
  desktop: { homeHostKey?: string | null; processes?: readonly P[] } | null | undefined,
  hostKeyOf: (p: P) => string
): string | null {
  if (!desktop) return null;
  const stored = homeConnectionKey(desktop.homeHostKey);
  if (stored) return stored;
  const first = desktop.processes?.find(countsForHome);
  return first ? hostKeyOf(first) : null;
}
