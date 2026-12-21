/**
 * The left rail's width rules (spec v11 §7.7). One module so the sidebar, its preference loader and
 * the tests that pin the policy cannot disagree about a number.
 */

/** Fresh-install width: everything in a desktop row renders at this size. */
export const RAIL_DEFAULT_WIDTH = 264;
/** Below this the rail collapses rather than squeezing its rows any further. */
export const RAIL_MIN_WIDTH = 180;
export const RAIL_MAX_WIDTH = 420;
/** Collapsed: monogram tiles with their badges, nothing else. */
export const RAIL_COLLAPSED_WIDTH = 48;

export const RAIL_PREF_WIDTH = 'sidebar.width';
export const RAIL_PREF_COLLAPSED = 'sidebar.collapsed';

/**
 * A stored width as the rail will use it. A stored value is KEPT, clamped into range — the old
 * loader dropped anything outside 180–350, so a user who had dragged to the old maximum and then
 * met a wider one lost the width they chose. Unparseable input is not a width: null, and the
 * caller keeps whatever it has.
 */
export function clampStoredRailWidth(value: string | null | undefined): number | null {
  if (value == null) return null;
  const w = parseInt(value, 10);
  if (!Number.isFinite(w)) return null;
  return Math.min(RAIL_MAX_WIDTH, Math.max(RAIL_MIN_WIDTH, w));
}

/** The least width the work keeps beside an open rail. */
export const RAIL_MIN_WORK_WIDTH = 400;

/**
 * The window is too narrow to give the rail its width and leave the work {@link RAIL_MIN_WORK_WIDTH}: a phone-sized
 * or snapped window, where a 264 px rail beside a 390 px window left the pane 126 px. Then the rail SHOWS collapsed
 * whatever the user's stored choice, and opening it lays it over the work instead of taking the work's width. The
 * stored choice is not touched, so the window widened again shows the rail as the user left it.
 */
export function railCrowdsWork(windowWidth: number, railWidth: number): boolean {
  return windowWidth > 0 && windowWidth - railWidth < RAIL_MIN_WORK_WIDTH;
}
