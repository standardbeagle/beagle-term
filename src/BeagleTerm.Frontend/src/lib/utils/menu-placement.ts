/**
 * Where a menu opened at a click point goes so that all of it is on screen. It opens down and to the
 * right of the point; where that would cross the window's edge it opens up (or left) of the point
 * instead — a menu opened from the bottom taskbar opens upward — and as a last resort it is pushed in
 * against the edge it would cross.
 */
export interface MenuPlacementInput {
  /** The click point. */
  x: number;
  y: number;
  /** The menu's own size. */
  width: number;
  height: number;
  /** The window's size. */
  viewportWidth: number;
  viewportHeight: number;
  /** Gap kept from the window's edge. */
  margin?: number;
}

export function placeMenu({ x, y, width, height, viewportWidth, viewportHeight, margin = 4 }: MenuPlacementInput): {
  left: number;
  top: number;
} {
  return {
    left: placeOnAxis(x, width, viewportWidth, margin),
    top: placeOnAxis(y, height, viewportHeight, margin)
  };
}

function placeOnAxis(point: number, size: number, extent: number, margin: number): number {
  if (point + size <= extent - margin) return point;
  if (point - size >= margin) return point - size;
  return Math.max(margin, extent - margin - size);
}
