/**
 * Where the question panel (NoticeColumn) sits, and how wide it is: on the right beside the desktop's tiles, or, where there is no
 * room for two side by side, a full sheet over them. It is never above a terminal. Decided from the AREA the panel and the tiles
 * share (NoticeFrame measures it), so the rail, the file tree, the ports drawer and the dock have already taken their room, and
 * neither the panel's own size nor the size the user gave it is part of the question: an answer that depended on it would change
 * its own input.
 *
 * The boundary has a margin in favour of where the panel already is (`PLACEMENT_HYSTERESIS`), so a window resting on it does not
 * flip back and forth.
 */

export type NoticePlacement = 'side' | 'sheet';

export interface Area {
  width: number;
  height: number;
}

/** From here the area holds the panel and the tiles beside each other. */
export const SIDE_MIN_WIDTH = 640;
/** How far past the boundary the area must go before a panel that is open moves. */
export const PLACEMENT_HYSTERESIS = 32;
/** Under this height the panel scrolls as a whole: its fixed rows alone would leave no room for the question. */
export const TIGHT_HEIGHT = 200;

export const PANEL_MIN_WIDTH = 300;
/** A question or a message, set at a readable measure. */
export const PANEL_TEXT_WIDTH = 460;
/** A page that says nothing of its width. */
export const PANEL_PAGE_WIDTH = 640;
/** What the tiles keep beside a panel that chose its own width: about 65 columns at the default font. */
export const TILES_USABLE_WIDTH = 560;
/** What they keep however wide the user drags the panel. */
export const TILES_LEAST_WIDTH = 160;

/** Where the panel goes in this area; `current` is where it is now, or null when it is not on screen. */
export function noticePlacement(area: Area, current: NoticePlacement | null): NoticePlacement {
  const margin = current === null ? 0 : current === 'side' ? PLACEMENT_HYSTERESIS : -PLACEMENT_HYSTERESIS;
  return area.width >= SIDE_MIN_WIDTH - margin ? 'side' : 'sheet';
}

/** The widest the user may drag it: most of the area. */
export function panelMaxWidth(areaWidth: number): number {
  return Math.round(Math.max(PANEL_MIN_WIDTH, areaWidth - TILES_LEAST_WIDTH));
}

/** The width it takes by itself, for content that would like `wants`: more than half of the area only where the tiles stay usable. */
export function panelFittingWidth(areaWidth: number, wants: number): number {
  const most = Math.max(Math.min(PANEL_TEXT_WIDTH, areaWidth / 2), Math.min(areaWidth * 0.6, areaWidth - TILES_USABLE_WIDTH));
  return Math.round(Math.max(PANEL_MIN_WIDTH, Math.min(wants, most)));
}

/**
 * The placement over time: what the frame holds. Two things besides the area decide when it may change.
 * While the user drags the resize handle the panel stays where it is (the handle would go from under the pointer), and the end of
 * the drag decides again, for an area that changed meanwhile.
 * And a panel that opens is placed by the area alone (`panelOpened`): the margin is for a panel on screen, so one
 * closed where the margin held it does not come back there.
 * Modelled in tests/Statewalk/models/checked/question-panel-placement.kdl.
 */
export interface PlacementState {
  placement: NoticePlacement;
  area: Area | null;
  dragging: boolean;
}

export const INITIAL_PLACEMENT: PlacementState = { placement: 'side', area: null, dragging: false };

/** Decides again, with the margin when `keeps`: the panel is on screen, so it has a place to keep. */
function settle(s: PlacementState, keeps: boolean): PlacementState {
  if (!s.area || s.dragging) return s;
  return { ...s, placement: noticePlacement(s.area, keeps ? s.placement : null) };
}

/** A panel appeared: placed by the area alone, wherever the last one was. */
export function panelOpened(s: PlacementState): PlacementState {
  return settle(s, false);
}

/** The area was measured. An empty one is a desktop that is not shown, and says nothing. */
export function areaMeasured(s: PlacementState, area: Area, open: boolean): PlacementState {
  if (area.width <= 0 || area.height <= 0) return s;
  if (s.area && s.area.width === area.width && s.area.height === area.height) return s;
  // Before the first measurement the panel had no place yet, only the initial one.
  return settle({ ...s, area }, open && s.area !== null);
}

/** The user took the resize handle, or let it go. */
export function draggingChanged(s: PlacementState, dragging: boolean, open: boolean): PlacementState {
  return settle({ ...s, dragging }, open);
}
