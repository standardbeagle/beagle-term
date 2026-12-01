import { describe, expect, it } from 'vitest';
import { labelWidth, lensesNeedIcons } from './LensTabs.svelte';

describe('LensTabs measurement', () => {
  it('reads a shown label by its box and a hidden one by its content', () => {
    // Shown: an inline span, scrollWidth 0.
    expect(labelWidth({ offsetWidth: 53, scrollWidth: 0 })).toBe(53);
    // Hidden in icon mode: a zero-width clipped box that must not widen its tab.
    expect(labelWidth({ offsetWidth: 0, scrollWidth: 53 })).toBe(53);
    expect(labelWidth(null)).toBe(0);
  });

  it('keeps icons while the hidden label still does not fit', () => {
    // Decided at the label's real width, so icon mode does not flip back to labels on its own.
    const hidden = { offsetWidth: 0, scrollWidth: 53 };
    expect(lensesNeedIcons([{ labelWidth: labelWidth(hidden), segmentWidth: 41 }])).toBe(true);
    expect(lensesNeedIcons([{ labelWidth: labelWidth(hidden), segmentWidth: 80 }])).toBe(false);
  });
});
