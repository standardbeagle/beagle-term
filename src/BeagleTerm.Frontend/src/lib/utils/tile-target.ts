/**
 * Resolves the target of `/attach`, `/fg`, `/kill` to a desktop-level PTY tile.
 *
 * The slash commands used to resolve on `sessionId` — the legacy `pty:*` id, which is never set
 * for a tile spawned through `process:spawn` or rendered by restore. So every current tile failed:
 * by id it matched nothing, and by name it matched and was then refused for having no session id,
 * with `undefined` as the explanation. A tile is named by its own id (the layout's), by the daemon
 * process it runs (`daemonProcessId`), by a legacy session id when it has one, or by its name.
 *
 * Every refusal carries its reason — a resolution that fails without one is a bug.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

export interface TileRef {
  desktopId: string;
  tile: DesktopProcess;
}

export type TileResolution = { ok: true; ref: TileRef } | { ok: false; error: string };

function idsOf(p: DesktopProcess): string[] {
  return [p.id, p.daemonProcessId, p.sessionId].filter((x): x is string => !!x);
}

/** Every PTY tile on every tab, with the desktop it is on. */
export function ptyTiles(desktops: readonly Desktop[]): TileRef[] {
  return desktops.flatMap((d) =>
    d.processes.filter((p) => p.type === 'pty').map((tile) => ({ desktopId: d.id, tile })));
}

/** A short, stable label for a tile in a list or an ambiguity message. */
export function tileShortId(p: DesktopProcess): string {
  return (p.daemonProcessId ?? p.sessionId ?? p.id).slice(0, 8);
}

export function resolveTileTarget(desktops: readonly Desktop[], target: string): TileResolution {
  const all = ptyTiles(desktops);
  const wanted = target.trim();
  if (all.length === 0) return { ok: false, error: 'No sessions available' };
  if (!wanted) return { ok: false, error: 'No session named' };

  // Exact id: the tile's own, the daemon process it runs, or a legacy session id.
  const byId = all.find((r) => idsOf(r.tile).includes(wanted));
  if (byId) return { ok: true, ref: byId };

  // Case-insensitive name.
  const lower = wanted.toLowerCase();
  const byName = all.filter((r) => r.tile.name.toLowerCase() === lower);
  if (byName.length === 1) return { ok: true, ref: byName[0] };
  if (byName.length > 1) {
    return {
      ok: false,
      error: `Ambiguous name "${wanted}": ${byName.map((r) => `${r.tile.name} (${tileShortId(r.tile)})`).join(', ')}`
    };
  }

  // A unique prefix of any id, or of the name.
  const prefix = all.filter((r) =>
    idsOf(r.tile).some((id) => id.startsWith(wanted)) || r.tile.name.toLowerCase().startsWith(lower));
  if (prefix.length === 1) return { ok: true, ref: prefix[0] };
  if (prefix.length > 1) {
    return {
      ok: false,
      error: `Ambiguous target "${wanted}": ${prefix.map((r) => `${r.tile.name} (${tileShortId(r.tile)})`).join(', ')}`
    };
  }

  return { ok: false, error: `No session matching "${wanted}"` };
}
