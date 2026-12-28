import { describe, it, expect } from 'vitest';
import {
  INITIAL_PLACEMENT, PANEL_MIN_WIDTH, PANEL_PAGE_WIDTH, PANEL_TEXT_WIDTH, PLACEMENT_HYSTERESIS, SIDE_MIN_WIDTH, TILES_LEAST_WIDTH, TILES_USABLE_WIDTH,
  areaMeasured, draggingChanged, noticePlacement, panelFittingWidth, panelMaxWidth, panelOpened, type NoticePlacement
} from './notice-placement';

const at = (width: number, height: number, current: NoticePlacement | null = null) => noticePlacement({ width, height }, current);

describe('noticePlacement: where the question panel goes', () => {
  it.each([
    [1600, 900, 'side', 'a wide desktop'],
    [820, 1100, 'side', 'a narrow window'],
    [1400, 2400, 'side', 'a portrait screen'],
    [700, 400, 'side', 'a short area'],
    [390, 850, 'sheet', 'as narrow as a phone'],
    [500, 400, 'sheet', 'too narrow for two']
  ] as const)('%i x %i: %s (%s)', (width, height, expected, _why) => {
    expect(at(width, height)).toBe(expected);
  });

  it('stays where it is within the margin of the boundary, and moves past it', () => {
    const [edge, m] = [SIDE_MIN_WIDTH, PLACEMENT_HYSTERESIS];
    expect([at(edge - 1, 800), at(edge, 800)]).toEqual(['sheet', 'side']);
    expect([at(edge - m, 800, 'side'), at(edge - m - 1, 800, 'side')]).toEqual(['side', 'sheet']);
    expect([at(edge + m - 1, 800, 'sheet'), at(edge + m, 800, 'sheet')]).toEqual(['sheet', 'side']);
  });
});

describe('how wide the panel is', () => {
  it('takes what its content would like where there is room, and no more', () => {
    expect(panelFittingWidth(1900, PANEL_TEXT_WIDTH)).toBe(PANEL_TEXT_WIDTH);
    expect(panelFittingWidth(1900, PANEL_PAGE_WIDTH)).toBe(PANEL_PAGE_WIDTH);
    expect(panelFittingWidth(1900, 5000)).toBe(1140);
  });

  it('leaves the tiles at least half, or a usable width, in any area it stands beside them in', () => {
    for (let area = SIDE_MIN_WIDTH; area <= 3000; area += 7) {
      const w = panelFittingWidth(area, 5000);
      expect(w).toBeGreaterThanOrEqual(PANEL_MIN_WIDTH);
      expect(w <= Math.ceil(area / 2) || area - w >= TILES_USABLE_WIDTH - 1, `${w} of ${area}`).toBe(true);
      expect(w).toBeLessThanOrEqual(panelMaxWidth(area));
    }
  });

  it('may be dragged over most of the area', () => {
    expect(panelMaxWidth(1900)).toBe(1900 - TILES_LEAST_WIDTH);
    expect(panelMaxWidth(200)).toBe(PANEL_MIN_WIDTH);
  });
});

/** The cases of tests/Statewalk/models/checked/question-panel-placement.kdl, against the real reducer. */
describe('the placement over time', () => {
  const wide = { width: 1500, height: 900 };
  const narrow = { width: 500, height: 900 };
  const between = { width: SIDE_MIN_WIDTH, height: 800 };

  it('follows the room while the handle is free, and stays within the margin', () => {
    let s = areaMeasured(INITIAL_PLACEMENT, wide, true);
    expect(s.placement).toBe('side');
    s = areaMeasured(s, between, true);
    expect(s.placement).toBe('side');
    s = areaMeasured(s, narrow, true);
    expect(s.placement).toBe('sheet');
    s = areaMeasured(s, between, true);
    expect(s.placement).toBe('sheet');
    expect(areaMeasured(s, wide, true).placement).toBe('side');
  });

  it.each([[wide, narrow, 'side', 'sheet'], [narrow, wide, 'sheet', 'side']] as const)(
    'does not move during a drag, and decides again at its end', (from, to, held, after) => {
      let s = draggingChanged(areaMeasured(INITIAL_PLACEMENT, from, true), true, true);
      s = areaMeasured(s, to, true);
      expect(s.placement).toBe(held);
      // No measurement follows the release: the size changed during the drag, once.
      expect(draggingChanged(s, false, true).placement).toBe(after);
    });

  it('stays after a drag that ends near a boundary', () => {
    let s = draggingChanged(areaMeasured(INITIAL_PLACEMENT, narrow, true), true, true);
    s = draggingChanged(areaMeasured(s, between, true), false, true);
    expect(s.placement).toBe('sheet');
  });

  it('a drag the panel was closed in ends, and the next panel goes where the room puts it', () => {
    let s = draggingChanged(areaMeasured(INITIAL_PLACEMENT, wide, true), true, true);
    s = draggingChanged(areaMeasured(s, narrow, true), false, false);
    expect(s).toMatchObject({ dragging: false, placement: 'sheet' });
  });

  it('keeps no margin for a panel that is not on screen', () => {
    const s = areaMeasured(INITIAL_PLACEMENT, narrow, false);
    expect(areaMeasured(s, between, false).placement).toBe('side');
  });

  it('opens where the area alone puts it, not where the margin held the last one', () => {
    // Just short of the boundary: a panel at the side stays there, a new one is a sheet.
    const nearlyNarrow = { width: SIDE_MIN_WIDTH - 10, height: 800 };
    let s = areaMeasured(areaMeasured(INITIAL_PLACEMENT, wide, true), nearlyNarrow, true);
    expect(s.placement).toBe('side');
    expect(panelOpened(s).placement).toBe('sheet');
    // And just past it, the other way round.
    const nearlyWide = { width: SIDE_MIN_WIDTH + 10, height: 800 };
    s = areaMeasured(areaMeasured(INITIAL_PLACEMENT, narrow, true), nearlyWide, true);
    expect(s.placement).toBe('sheet');
    expect(panelOpened(s).placement).toBe('side');
  });

  it('gives a panel open from the start no margin either', () => {
    expect(areaMeasured(INITIAL_PLACEMENT, { width: SIDE_MIN_WIDTH - 10, height: 800 }, true).placement).toBe('sheet');
  });

  it('an area of no size (a desktop that is not shown) changes nothing', () => {
    const s = areaMeasured(INITIAL_PLACEMENT, narrow, true);
    expect(areaMeasured(s, { width: 0, height: 0 }, true)).toBe(s);
  });
});
