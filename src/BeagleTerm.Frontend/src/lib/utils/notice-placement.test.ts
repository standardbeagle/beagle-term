import { describe, it, expect } from 'vitest';
import {
  INITIAL_PLACEMENT, NOMINAL_PANEL_WIDTH, PLACEMENT_HYSTERESIS, SHORT_SIDE_MIN_WIDTH, SIDE_MIN_WIDTH, STACK_MIN_HEIGHT,
  TOP_ASKING_HEIGHT, TOP_READABLE_HEIGHT, TOP_TILES_HEIGHT, areaMeasured, draggingChanged, panelOpened, noticePanelMaxHeight, noticePlacement, type NoticePlacement
} from './notice-placement';
import { NOTICE_COLUMN_DEFAULT_WIDTH } from '$lib/stores/notice-column.svelte';

const at = (width: number, height: number, current: NoticePlacement | null = null) => noticePlacement({ width, height }, current);

describe('noticePlacement: where the question panel goes', () => {
  it.each([
    [1600, 900, 'side', 'a wide desktop'],
    [1078, 700, 'side', 'a laptop, less the rail and a narrow dock'],
    [3440, 1300, 'side', 'an ultrawide'],
    [700, 1400, 'top', 'a portrait screen'],
    [1400, 2400, 'top', 'a portrait screen wide enough for both'],
    [900, 850, 'top', 'a narrow window'],
    [440, 850, 'top', 'a very narrow window'],
    [1000, 400, 'side', 'a short and wide area'],
    [700, 400, 'side', 'a short area that can still be split'],
    [500, 400, 'top', 'too small for either: full width, so the question can be read'],
    [300, 200, 'top', 'tiny']
  ] as const)('%i x %i: %s (%s)', (width, height, expected, _why) => {
    expect(at(width, height)).toBe(expected);
  });

  it('reckons with a panel of the default width, not with the one on screen', () => {
    expect(NOMINAL_PANEL_WIDTH).toBe(NOTICE_COLUMN_DEFAULT_WIDTH);
  });

  it.each([
    ['width', SIDE_MIN_WIDTH, (v: number) => [v, 800]],
    ['shape', 1200, (v: number) => [v, 1200]],
    ['shortness', SHORT_SIDE_MIN_WIDTH, (v: number) => [v, 400]]
  ] as const)('stays where it is within the margin of the %s boundary, and moves past it', (_name, edge, areaAt) => {
    const place = (v: number, current: NoticePlacement | null) => { const [w, h] = areaAt(v); return at(w, h, current); };
    const m = PLACEMENT_HYSTERESIS;
    // Nothing on screen: the plain boundary.
    expect([place(edge - 1, null), place(edge, null)]).toEqual(['top', 'side']);
    expect([place(edge - m, 'side'), place(edge - m - 1, 'side')]).toEqual(['side', 'top']);
    expect([place(edge + m - 1, 'top'), place(edge + m, 'top')]).toEqual(['top', 'side']);
  });

  it('has the same margin on the height that is too short to stack', () => {
    const m = PLACEMENT_HYSTERESIS;
    expect([at(800, STACK_MIN_HEIGHT + m - 1, 'side'), at(800, STACK_MIN_HEIGHT + m, 'side')]).toEqual(['side', 'top']);
    expect([at(800, STACK_MIN_HEIGHT - m, 'top'), at(800, STACK_MIN_HEIGHT - m - 1, 'top')]).toEqual(['top', 'side']);
  });

  it('settles: asked again about the same area, the answer does not change', () => {
    for (let width = 200; width <= 2000; width += 12) {
      for (let height = 150; height <= 1600; height += 17) {
        for (const from of [null, 'side', 'top'] as const) {
          const first = at(width, height, from);
          expect(at(width, height, first), `${width}x${height} from ${from}`).toBe(first);
        }
      }
    }
  });
});

describe('noticePanelMaxHeight: how high it may be on top', () => {
  const message = { chosen: false, asking: false };
  const question = { chosen: false, asking: true };
  it('is 45% of the area for a message, 60% for a question, 70% once the user chose a height', () => {
    expect(noticePanelMaxHeight(1300, message)).toBe(585);
    expect(noticePanelMaxHeight(1300, question)).toBe(780);
    expect(noticePanelMaxHeight(1300, { ...message, chosen: true })).toBe(910);
    expect(noticePanelMaxHeight(1300, { ...question, chosen: true })).toBe(910);
  });
  it('gives a question in a low window more than its share, as long as the tiles keep some rows', () => {
    expect(noticePanelMaxHeight(620, question)).toBe(TOP_ASKING_HEIGHT);
    expect(noticePanelMaxHeight(540, question)).toBe(540 - TOP_TILES_HEIGHT);
    // A height the user chose is never held below that.
    expect(noticePanelMaxHeight(540, { ...question, chosen: true })).toBe(378);
    expect(noticePanelMaxHeight(590, { ...question, chosen: true })).toBe(413);
  });
  it('never gives a question less than a message, nor less for a higher window', () => {
    for (const chosen of [false, true]) {
      let last = 0;
      for (let h = 100; h <= 2000; h += 7) {
        const q = noticePanelMaxHeight(h, { chosen, asking: true });
        expect(q).toBeGreaterThanOrEqual(noticePanelMaxHeight(h, { chosen, asking: false }));
        expect(q).toBeGreaterThanOrEqual(last);
        expect(q).toBeLessThanOrEqual(h);
        last = q;
      }
    }
  });
  it('never goes below what a question needs to be read, nor above the area', () => {
    expect(noticePanelMaxHeight(400, message)).toBe(TOP_READABLE_HEIGHT);
    expect(noticePanelMaxHeight(400, question)).toBe(TOP_READABLE_HEIGHT);
    expect(noticePanelMaxHeight(180, question)).toBe(180);
    expect(noticePanelMaxHeight(180, { chosen: true, asking: false })).toBe(180);
  });
});

/** The cases of tests/Statewalk/models/checked/question-panel-placement.kdl, against the real reducer. */
describe('the placement over time', () => {
  const wide = { width: 1500, height: 900 };
  const narrow = { width: 700, height: 900 };
  const between = { width: SIDE_MIN_WIDTH, height: 800 };

  it('follows the room while the handle is free, and stays within the margin', () => {
    let s = areaMeasured(INITIAL_PLACEMENT, wide, true);
    expect(s.placement).toBe('side');
    s = areaMeasured(s, between, true);
    expect(s.placement).toBe('side');
    s = areaMeasured(s, narrow, true);
    expect(s.placement).toBe('top');
    s = areaMeasured(s, between, true);
    expect(s.placement).toBe('top');
    expect(areaMeasured(s, wide, true).placement).toBe('side');
  });

  it.each([[wide, narrow, 'side', 'top'], [narrow, wide, 'top', 'side']] as const)(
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
    expect(s.placement).toBe('top');
  });

  it('a drag the panel was closed in ends, and the next panel goes where the room puts it', () => {
    let s = draggingChanged(areaMeasured(INITIAL_PLACEMENT, wide, true), true, true);
    s = draggingChanged(areaMeasured(s, narrow, true), false, false);
    expect(s).toMatchObject({ dragging: false, placement: 'top' });
  });

  it('keeps no margin for a panel that is not on screen', () => {
    const s = areaMeasured(INITIAL_PLACEMENT, narrow, false);
    expect(areaMeasured(s, between, false).placement).toBe('side');
  });

  it('opens where the area alone puts it, not where the margin held the last one', () => {
    // Just short of the boundary: a panel at the side stays there, a new one goes on top.
    const nearlyNarrow = { width: SIDE_MIN_WIDTH - 10, height: 800 };
    let s = areaMeasured(areaMeasured(INITIAL_PLACEMENT, wide, true), nearlyNarrow, true);
    expect(s.placement).toBe('side');
    expect(panelOpened(s).placement).toBe('top');
    // And just past it, the other way round.
    const nearlyWide = { width: SIDE_MIN_WIDTH + 10, height: 800 };
    s = areaMeasured(areaMeasured(INITIAL_PLACEMENT, narrow, true), nearlyWide, true);
    expect(s.placement).toBe('top');
    expect(panelOpened(s).placement).toBe('side');
  });

  it('gives a panel open from the start no margin either', () => {
    expect(areaMeasured(INITIAL_PLACEMENT, { width: SIDE_MIN_WIDTH - 10, height: 800 }, true).placement).toBe('top');
  });

  it('an area of no size (a desktop that is not shown) changes nothing', () => {
    const s = areaMeasured(INITIAL_PLACEMENT, narrow, true);
    expect(areaMeasured(s, { width: 0, height: 0 }, true)).toBe(s);
  });
});
