import { describe, expect, it } from 'vitest';
import { countIsDot, labelWidth, lensesNeedIcons, tabLayout } from './LensTabs.svelte';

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
    const hidden = { labelWidth: labelWidth({ offsetWidth: 0, scrollWidth: 53 }), countWidth: 0 };
    expect(lensesNeedIcons([hidden], 41)).toBe(true);
    expect(lensesNeedIcons([hidden], 80)).toBe(false);
  });

  it('lets a long word take the room a short one leaves', () => {
    // Inbox with its count, Desktops, Projects, Backlog, Fleet: 312 px with their padding, in the 316 px of the widest rail.
    const words = [[34, 14], [54, 0], [48, 0], [49, 0], [29, 0]].map(([labelWidth, countWidth]) => ({ labelWidth, countWidth }));
    expect(lensesNeedIcons(words, 316)).toBe(false);
    // An equal share would be 63 px, which "Desktops" and its padding is not. All five together need 312.
    expect(lensesNeedIcons(words, 311)).toBe(true);
  });
});

describe('countIsDot — the number wherever it fits beside five icons', () => {
  it.each([[1, 104, true], [1, 105, false], [12, 111, true], [12, 112, false], [120, 118, true], [120, 119, false]])(
    '%i waiting in %i px: %j', (count, width, dot) => expect(countIsDot(count, 5, width)).toBe(dot));
});

describe('tabLayout: the words go where they fit', () => {
  // Desktops, Projects, Inbox and More: 226 px with their padding.
  const tabs = [54, 48, 34, 26].map((labelWidth) => ({ labelWidth, countWidth: 0 }));
  it.each([[226, 300, 'beside'], [225, 300, 'line'], [225, 226, 'line'], [225, 225, 'icons']])(
    '%i px beside the buttons, %i px on a line: %s', (beside, line, want) => expect(tabLayout(tabs, beside, line, true)).toBe(want));
  it('stays on one line, as icons, while no tab is put away', () => {
    expect(tabLayout(tabs, 225, 300, false)).toBe('icons');
    expect(tabLayout(tabs, 226, 300, false)).toBe('beside');
  });
});
