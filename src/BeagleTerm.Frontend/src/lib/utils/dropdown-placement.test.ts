import { describe, it, expect } from 'vitest';
import { resolveDropdownPlacement, DEFAULT_PLACEMENT_LIMITS } from '$lib/utils/dropdown-placement';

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
