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

/** The share of the area's height a panel on top takes at most while it fits its content: a message to read. */
export const TOP_MAX_SHARE = 0.45;
/** The same for one that asks: answering it is what the user is here for, and its fixed rows are part of it. */
export const TOP_MAX_SHARE_ASKING = 0.6;
/** In a low window a question goes past its share up to this, as long as the tiles keep `TOP_TILES_HEIGHT`. */
export const TOP_ASKING_HEIGHT = 420;
/** What the tiles keep then: a terminal of a few rows with its bars. */
export const TOP_TILES_HEIGHT = 180;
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

/** What decides how tall a panel on top may be, besides the area. */
export interface PanelHeightFor {
  /** The user gave it a height. */
  chosen: boolean;
  /** It shows a question that still takes an answer. */
  asking: boolean;
}

/** The tallest a panel on top may be in an area this high. A height the user chose is never held below what fits by itself. */
export function noticePanelMaxHeight(areaHeight: number, { chosen, asking }: PanelHeightFor): number {
  const fitting = asking
    ? Math.max(areaHeight * TOP_MAX_SHARE_ASKING, Math.min(TOP_ASKING_HEIGHT, areaHeight - TOP_TILES_HEIGHT))
    : areaHeight * TOP_MAX_SHARE;
  const most = chosen ? Math.max(fitting, areaHeight * TOP_MAX_SHARE_CHOSEN) : fitting;
  return Math.round(Math.min(areaHeight, Math.max(most, TOP_READABLE_HEIGHT)));
}

/**
 * The placement over time: what the frame holds. Two things besides the area decide when it may change.
 * While the user drags the resize handle the panel stays where it is (the handle would jump to another
 * edge under the pointer), and the end of the drag decides again, for an area that changed meanwhile.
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
