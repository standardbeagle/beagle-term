/**
 * Where a popup anchored to a row should open, and how tall it may be.
 *
 * The command input is not always at the bottom of the window — it moves with the desktop
 * layout, and a pane whose input sits near the top had its completion list rendered
 * off-screen above it, because the placement was a hard-coded `bottom: 100%`.
 *
 * Above stays the preference (it is the shell convention, and it keeps the list off the
 * output the user is reading); the flip happens only when the space above cannot hold a
 * usable list AND below is genuinely roomier.
 */

export interface PlacementBounds {
  /** Viewport-relative top edge of the anchor row. */
  top: number;
  /** Viewport-relative bottom edge of the anchor row. */
  bottom: number;
  /** Viewport height. */
  viewportHeight: number;
}

export interface DropdownPlacement {
  placement: 'above' | 'below';
  maxHeight: number;
}

export interface PlacementLimits {
  /** Space left between the row and the popup. */
  gap: number;
  /** Tallest the popup is ever allowed to be. */
  maxHeight: number;
  /** Below this, a list shows too few rows to be worth opening into. */
  minHeight: number;
}

export const DEFAULT_PLACEMENT_LIMITS: PlacementLimits = {
  gap: 4,
  maxHeight: 200,
  minHeight: 96,
};

/**
 * The command bar's help popup: taller than the list can be, and it needs more room before it
 * is worth opening on a side — a squeezed popup scrolls its syntax out of sight.
 */
export const HELP_PLACEMENT_LIMITS: PlacementLimits = {
  gap: 4,
  maxHeight: 360,
  minHeight: 140,
};

export function resolveDropdownPlacement(
  bounds: PlacementBounds,
  limits: PlacementLimits = DEFAULT_PLACEMENT_LIMITS,
): DropdownPlacement {
  const above = bounds.top - limits.gap;
  const below = bounds.viewportHeight - bounds.bottom - limits.gap;

  const placeAbove = above >= limits.minHeight || above >= below;
  const available = placeAbove ? above : below;

  return {
    placement: placeAbove ? 'above' : 'below',
    // Clamped up to minHeight on purpose: in a window too short for either side, a list
    // that overflows its space is still usable, an empty 0px one is not.
    maxHeight: Math.max(limits.minHeight, Math.min(limits.maxHeight, Math.floor(available))),
  };
}
