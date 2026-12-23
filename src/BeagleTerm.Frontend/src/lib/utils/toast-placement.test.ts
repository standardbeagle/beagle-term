import { describe, it, expect } from 'vitest';
import { placeToasts, TOAST_BOTTOM, TOAST_GAP, TOAST_ROOM, TOAST_TOP, type Box } from './toast-placement';

const view = { viewportHeight: 800, left: 900, right: 1264, height: 120 };
const bar = (top: number, bottom: number, left = 200, right = 1270): Box => ({ left, right, top, bottom });

/** The stack as drawn: as tall as it wants, or as tall as it may be. */
function drawn(input: Parameters<typeof placeToasts>[0]) {
  const { bottom, maxHeight } = placeToasts(input);
  const low = input.viewportHeight - bottom;
  return { top: low - Math.min(input.height, maxHeight), bottom: low };
}

describe('placeToasts', () => {
  it('sits above the status bar when nothing is in its column', () => {
    expect(placeToasts({ ...view, bars: [] })).toEqual({ bottom: TOAST_BOTTOM, maxHeight: 800 - TOAST_BOTTOM - TOAST_TOP });
    expect(placeToasts({ ...view, bars: [bar(720, 760, 200, 880)] }).bottom).toBe(TOAST_BOTTOM);
  });

  it('moves above a command bar at the bottom, and further up when the bar grows for a question', () => {
    expect(drawn({ ...view, bars: [bar(720, 760)] }).bottom).toBe(720 - TOAST_GAP);
    expect(drawn({ ...view, bars: [bar(660, 760)] }).bottom).toBe(660 - TOAST_GAP);
  });

  it('stays at the bottom when the command bar is at the top', () => {
    expect(placeToasts({ ...view, bars: [bar(60, 100)] })).toEqual({ bottom: TOAST_BOTTOM, maxHeight: 800 - TOAST_BOTTOM - 100 - TOAST_GAP });
  });

  it('passes over a stretch between two bars that is too short for it', () => {
    const bars = [bar(720, 760), bar(560, 640)];
    expect(drawn({ ...view, height: 60, bars }).bottom).toBe(720 - TOAST_GAP);
    expect(drawn({ ...view, height: 120, bars }).bottom).toBe(560 - TOAST_GAP);
  });

  it('takes the tallest free stretch, and scrolls in it, when none holds it all', () => {
    const bars = [bar(720, 760), bar(300, 340)];
    expect(placeToasts({ ...view, height: 2000, bars })).toEqual({ bottom: 800 - 720 + TOAST_GAP, maxHeight: 720 - 340 - 2 * TOAST_GAP });
  });

  it('touches no bar in its column, wherever the bars are', () => {
    for (let a = 0; a < 760; a += 40) {
      for (let b = 0; b < 760; b += 40) {
        for (const height of [40, 200, 900]) {
          const bars = [bar(a, a + 40), bar(b, b + 90)];
          const box = drawn({ ...view, height, bars });
          for (const at of bars) expect(box.bottom <= at.top || box.top >= at.bottom, `${a} ${b} ${height}`).toBe(true);
        }
      }
    }
  });

  it("keeps clear of the leader's menu too, where the window has room for both", () => {
    const menu = bar(400, 728, 260, 1020);
    expect(drawn({ ...view, bars: [bar(60, 100)], menu }).bottom).toBe(400 - TOAST_GAP);
  });

  it('stays readable in a window too short for the menu and the stack, and still touches no bar', () => {
    const input = { ...view, viewportHeight: 360, bars: [bar(290, 324)], menu: bar(24, 288, 12, 1250) };
    expect(placeToasts(input)).toEqual({ bottom: 360 - 290 + TOAST_GAP, maxHeight: 290 - TOAST_GAP - TOAST_TOP });
  });

  it('is never too short to read and close, even with no free place at all', () => {
    expect(placeToasts({ ...view, bars: [bar(40, 790)] }).maxHeight).toBe(TOAST_ROOM);
  });

  it('keeps its × below the tabs when the only free place is a sliver under them', () => {
    // A command of ten lines at the bottom of a short window: its bar starts 57px from the window's top.
    const box = drawn({ ...view, viewportHeight: 300, height: 400, bars: [bar(57, 272)] });
    expect(box.top).toBe(TOAST_TOP);
    expect(box.bottom - box.top).toBe(TOAST_ROOM);
  });

  it('ignores a bar that is not drawn', () => {
    expect(placeToasts({ ...view, bars: [{ left: 0, right: 2000, top: 0, bottom: 0 }] }).maxHeight).toBe(800 - TOAST_BOTTOM - TOAST_TOP);
  });
});
