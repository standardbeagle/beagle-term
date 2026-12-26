/**
 * The place of a panel popped out over the window: moved by its top, resized at any edge or corner, by pointer or by arrow keys,
 * and always whole inside the window. Pure: the window's size is given each time, so a smaller window moves the panel in rather
 * than leave its controls out of reach, and a larger one brings back the place the user chose.
 */
export interface Rect { left: number; top: number; width: number; height: number }
export interface Room { width: number; height: number }
/** Which edges a resize moves: 'n', 'se', … */
export type Edge = 'n' | 'e' | 's' | 'w' | 'ne' | 'nw' | 'se' | 'sw';

export const EDGES: readonly Edge[] = ['n', 'e', 's', 'w', 'ne', 'nw', 'se', 'sw'];
export const FLOAT_MIN_WIDTH = 320;
export const FLOAT_MIN_HEIGHT = 220;
/** What stays free around a panel that is as large as it can be. */
export const FLOAT_MARGIN = 8;

const between = (n: number, least: number, most: number) => Math.round(Math.max(least, Math.min(most, n)));

/** The rect made to fit: no larger than the window allows, then moved in whole. */
export function fitRect(r: Rect, room: Room): Rect {
  const width = between(r.width, Math.min(FLOAT_MIN_WIDTH, room.width), room.width);
  const height = between(r.height, Math.min(FLOAT_MIN_HEIGHT, room.height), room.height);
  return { width, height, left: between(r.left, 0, room.width - width), top: between(r.top, 0, room.height - height) };
}

/** Where a panel is popped out to when the user has no place for it yet: near the right, where it was docked. */
export function firstRect(room: Room): Rect {
  const width = Math.min(520, room.width - 2 * FLOAT_MARGIN);
  const height = Math.min(620, Math.round(room.height * 0.75));
  return fitRect({ width, height, left: room.width - width - 48, top: 64 }, room);
}

export function moveRect(r: Rect, dx: number, dy: number, room: Room): Rect {
  return fitRect({ ...r, left: r.left + dx, top: r.top + dy }, room);
}

/** The edge follows the pointer; the opposite one stays where it is, at the smallest size and at the window's edge too. */
export function resizeRect(r: Rect, edge: Edge, dx: number, dy: number, room: Room): Rect {
  const right = r.left + r.width;
  const bottom = r.top + r.height;
  let { left, top, width, height } = r;
  if (edge.includes('e')) width = between(width + dx, FLOAT_MIN_WIDTH, room.width - left);
  if (edge.includes('w')) {
    left = between(left + dx, 0, right - FLOAT_MIN_WIDTH);
    width = right - left;
  }
  if (edge.includes('s')) height = between(height + dy, FLOAT_MIN_HEIGHT, room.height - top);
  if (edge.includes('n')) {
    top = between(top + dy, 0, bottom - FLOAT_MIN_HEIGHT);
    height = bottom - top;
  }
  return fitRect({ left, top, width, height }, room);
}

/** A stored rect, or null when it is not one. */
export function parseRect(value: string | null | undefined): Rect | null {
  if (!value) return null;
  try {
    const r = JSON.parse(value) as Partial<Rect> | null;
    const ok = r && (['left', 'top', 'width', 'height'] as const).every((k) => typeof r[k] === 'number' && Number.isFinite(r[k]));
    return ok ? { left: r.left!, top: r.top!, width: r.width!, height: r.height! } : null;
  } catch {
    return null;
  }
}
