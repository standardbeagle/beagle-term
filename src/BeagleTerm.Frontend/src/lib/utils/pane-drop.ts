/**
 * Where a pane dragged by its header lands, Windows-snap style: each pane under the pointer is cut
 * into five zones — a band along each edge and the middle — and the zone under the pointer lights
 * with a translucent preview of the space the pane will take. No icons to aim at; the zone is the
 * target.
 *
 *   left / right / top / bottom → the dragged pane splits the target that way (tmux join-pane
 *                                  -h/-v, -b for left and top: desktop-panes `movePane`)
 *   center                      → the two panes swap places (tmux swap-pane)
 *
 * Pure geometry and the zone → layout-operation mapping; process-drag.svelte.ts owns the drag and
 * the stores own the layout.
 */
import type { SplitOptions } from './pane-layout';

export type PaneDropZone = 'left' | 'right' | 'top' | 'bottom' | 'center';

export interface Box {
  left: number;
  top: number;
  width: number;
  height: number;
}

/** How deep each edge band reaches into the pane, as a fraction of its width or height. */
export const EDGE_BAND = 0.3;

/** The zone of `box` under (x, y); null outside it. A corner belongs to the nearer edge. */
export function dropZoneAt(box: Box, x: number, y: number): PaneDropZone | null {
  if (box.width <= 0 || box.height <= 0) return null;
  const fx = (x - box.left) / box.width;
  const fy = (y - box.top) / box.height;
  if (fx < 0 || fx > 1 || fy < 0 || fy > 1) return null;
  const edges: [PaneDropZone, number][] = [['left', fx], ['right', 1 - fx], ['top', fy], ['bottom', 1 - fy]];
  let best = edges[0];
  for (const e of edges) if (e[1] < best[1]) best = e;
  return best[1] < EDGE_BAND ? best[0] : 'center';
}

/** The space the dragged pane takes for a zone: the target's half on that side, or all of it. */
export function dropPreview(box: Box, zone: PaneDropZone): Box {
  const { left, top, width, height } = box;
  switch (zone) {
    case 'left': return { left, top, width: width / 2, height };
    case 'right': return { left: left + width / 2, top, width: width / 2, height };
    case 'top': return { left, top, width, height: height / 2 };
    case 'bottom': return { left, top: top + height / 2, width, height: height / 2 };
    case 'center': return { ...box };
  }
}

/** The split an edge zone makes (tmux -h / -v, -b); null for the middle, which swaps. */
export function splitForZone(zone: PaneDropZone): SplitOptions | null {
  switch (zone) {
    case 'left': return { dir: 'h', before: true };
    case 'right': return { dir: 'h' };
    case 'top': return { dir: 'v', before: true };
    case 'bottom': return { dir: 'v' };
    case 'center': return null;
  }
}

/** What a drop in a zone does, said by the chip that follows the pointer. */
export function dropZoneHint(zone: PaneDropZone): string {
  switch (zone) {
    case 'left': return 'Release: left of this pane';
    case 'right': return 'Release: right of this pane';
    case 'top': return 'Release: above this pane';
    case 'bottom': return 'Release: below this pane';
    case 'center': return 'Release: swap with this pane';
  }
}
