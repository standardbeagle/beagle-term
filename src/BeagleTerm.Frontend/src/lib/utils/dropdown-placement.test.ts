import { describe, it, expect } from 'vitest';
import { resolveDropdownPlacement, DEFAULT_PLACEMENT_LIMITS, HELP_PLACEMENT_LIMITS } from '$lib/utils/dropdown-placement';

const VIEWPORT = 800;

describe('resolveDropdownPlacement', () => {
  it('opens above when the input row sits at the bottom of the window', () => {
    const result = resolveDropdownPlacement({ top: 760, bottom: 800, viewportHeight: VIEWPORT });
    expect(result.placement).toBe('above');
    expect(result.maxHeight).toBe(DEFAULT_PLACEMENT_LIMITS.maxHeight);
  });

  it('flips below when the row is at the top and there is no usable room above', () => {
    const result = resolveDropdownPlacement({ top: 8, bottom: 48, viewportHeight: VIEWPORT });
    expect(result.placement).toBe('below');
    expect(result.maxHeight).toBe(DEFAULT_PLACEMENT_LIMITS.maxHeight);
  });

  it('stays above when the space above is tight but still usable', () => {
    // 100px above clears minHeight, so it does not flip even though below is far roomier.
    const result = resolveDropdownPlacement({ top: 104, bottom: 144, viewportHeight: VIEWPORT });
    expect(result.placement).toBe('above');
    expect(result.maxHeight).toBe(100);
  });

  it('caps the height to the space actually available', () => {
    const result = resolveDropdownPlacement({ top: 154, bottom: 194, viewportHeight: VIEWPORT });
    expect(result.maxHeight).toBe(150);
  });

  it('prefers above when neither side can hold a usable list but above is roomier', () => {
    const result = resolveDropdownPlacement({ top: 60, bottom: 100, viewportHeight: 130 });
    expect(result.placement).toBe('above');
  });

  it('never returns a height too short to show rows', () => {
    const result = resolveDropdownPlacement({ top: 10, bottom: 50, viewportHeight: 60 });
    expect(result.maxHeight).toBe(DEFAULT_PLACEMENT_LIMITS.minHeight);
  });
});

describe('resolveDropdownPlacement with the help popup limits', () => {
  const help = (top: number, bottom: number, viewportHeight = 900) =>
    resolveDropdownPlacement({ top, bottom, viewportHeight }, HELP_PLACEMENT_LIMITS);

  it('opens above a command bar at the bottom of the window', () => {
    const result = help(840, 880);
    expect(result.placement).toBe('above');
    expect(result.maxHeight).toBe(HELP_PLACEMENT_LIMITS.maxHeight);
  });

  it('opens below a command bar at the top of the window', () => {
    // Settings → Command input position: Top puts the bar under the tab strip.
    const result = help(72, 112);
    expect(result.placement).toBe('below');
    expect(result.maxHeight).toBe(HELP_PLACEMENT_LIMITS.maxHeight);
  });

  it('flips sooner than the list does: room for a list is not room for the popup', () => {
    // 116px above holds a completion list but not the popup.
    expect(resolveDropdownPlacement({ top: 120, bottom: 160, viewportHeight: 900 }).placement).toBe('above');
    expect(help(120, 160).placement).toBe('below');
  });

  it('caps its height to the room on the side it took', () => {
    // A bar in a split's lower pane, 200px from the bottom edge: above wins, capped at the max;
    // a bar at the top of a short window gets what is below it.
    expect(help(400, 440, 640).maxHeight).toBe(HELP_PLACEMENT_LIMITS.maxHeight);
    expect(help(40, 80, 300)).toEqual({ placement: 'below', maxHeight: 216 });
  });
});
