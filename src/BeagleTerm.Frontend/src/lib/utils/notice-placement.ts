/**
 * Where the question panel (NoticeColumn) sits: beside the desktop's tiles on the right, or on top of
 * them at full width. Decided from the AREA the panel and the tiles share (NoticeFrame measures it), so
 * the rail, the file tree, the ports drawer and the dock have already taken their room, and neither the
 * panel's own size nor the size the user gave it is part of the question: an answer that depended on it
 * would change its own input.
 *
 * The rule:
 * - **side** when the tiles keep a usable width next to a panel of the default width, and the area is
 *   not taller than it is wide;
 * - **side** too when the area is too short to stack the two, as long as it is wide enough to split;
 * - **top** otherwise: narrow, portrait, or too small for either (there the panel may take more of the
 *   height, `noticePanelMaxHeight`, because reading the question comes before seeing the terminal).
 *
 * Every boundary has a margin in favour of where the panel already is (`PLACEMENT_HYSTERESIS`), so a
 * window resting on a boundary does not flip back and forth.
 */

export type NoticePlacement = 'side' | 'top';

export interface Area {
  width: number;
  height: number;
}

/** The narrowest the tiles should get beside the panel: about 65 columns at the default font. */
export const USABLE_TILES_WIDTH = 560;
/** The panel's default width (`NOTICE_COLUMN_DEFAULT_WIDTH`), never the user's own. */
export const NOMINAL_PANEL_WIDTH = 460;
/** From here the tiles keep a usable width beside the panel. */
export const SIDE_MIN_WIDTH = NOMINAL_PANEL_WIDTH + USABLE_TILES_WIDTH;
/** Shorter than this, a panel on top leaves the tiles only a few rows. */
export const STACK_MIN_HEIGHT = 520;
/** A short area is still split side by side down to this width; narrower, neither fits. */
export const SHORT_SIDE_MIN_WIDTH = 640;
/** How far past a boundary the area must go before a panel that is open moves. */
export const PLACEMENT_HYSTERESIS = 32;

/** The share of the area's height a panel on top takes at most while it fits its content. */
export const TOP_MAX_SHARE = 0.45;
/** The share the user may give it (as `max-width: 70%` is for the side). */
export const TOP_MAX_SHARE_CHOSEN = 0.7;
/** What a question needs to be read and answered, whatever the area: the shares never cap it below this. */
export const TOP_READABLE_HEIGHT = 260;
/** Under this height the panel scrolls as a whole: its fixed rows alone would leave no room for the question. */
export const TIGHT_HEIGHT = 200;

/** Where the panel goes in this area; `current` is where it is now, or null when it is not on screen. */
export function noticePlacement(area: Area, current: NoticePlacement | null): NoticePlacement {
  // Positive favours the side, negative the top.
  const margin = current === null ? 0 : current === 'side' ? PLACEMENT_HYSTERESIS : -PLACEMENT_HYSTERESIS;
  const { width, height } = area;
  const roomBeside = width >= SIDE_MIN_WIDTH - margin;
  const landscape = width >= height - margin;
  const tooShortToStack = height < STACK_MIN_HEIGHT + margin && width >= SHORT_SIDE_MIN_WIDTH - margin;
  return (roomBeside && landscape) || tooShortToStack ? 'side' : 'top';
}

/** The tallest a panel on top may be in an area this high: fitting its content, or at a height the user chose. */
export function noticePanelMaxHeight(areaHeight: number, chosen: boolean): number {
  const share = areaHeight * (chosen ? TOP_MAX_SHARE_CHOSEN : TOP_MAX_SHARE);
  return Math.round(Math.min(areaHeight, Math.max(share, TOP_READABLE_HEIGHT)));
}

/**
 * The placement over time: what the frame holds. Two things besides the area decide when it may change.
 * While the user drags the resize handle the panel stays where it is (the handle would jump to another
 * edge under the pointer), and the end of the drag decides again, for an area that changed meanwhile.
 * A panel that is not on screen has no place to keep, so it opens where the area puts it, without the margin.
 * Modelled in tests/Statewalk/models/question-panel-placement.kdl.
 */
export interface PlacementState {
  placement: NoticePlacement;
  area: Area | null;
  dragging: boolean;
}

export const INITIAL_PLACEMENT: PlacementState = { placement: 'side', area: null, dragging: false };

function settle(s: PlacementState, open: boolean): PlacementState {
  if (!s.area || s.dragging) return s;
  return { ...s, placement: noticePlacement(s.area, open ? s.placement : null) };
}

/** The area was measured. An empty one is a desktop that is not shown, and says nothing. */
export function areaMeasured(s: PlacementState, area: Area, open: boolean): PlacementState {
  if (area.width <= 0 || area.height <= 0) return s;
  if (s.area && s.area.width === area.width && s.area.height === area.height) return s;
  return settle({ ...s, area }, open);
}

/** The user took the resize handle, or let it go. */
export function draggingChanged(s: PlacementState, dragging: boolean, open: boolean): PlacementState {
  return settle({ ...s, dragging }, open);
}
