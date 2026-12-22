import { describe, expect, it } from 'vitest';
import type { ActivityState } from './activity-state';
import { moveBorder, parsePaneLayout, pinSplit, presetLayout, rects, splitPane, unpinSplit, type PaneLayout } from './pane-layout';
import {
  autoSizeLayout, LIVE_MIN_PX, paneDemand, paneMode, paneModes, sharesFor, STRIP_PX, TEXT_MAX_PX, type PaneArea
} from './pane-sizing';

const area: PaneArea = { w: 1200, h: 800 };
const states = (s: Record<string, ActivityState>) => new Map(Object.entries(s));
const sideBySide = (...ids: string[]): PaneLayout => ({ root: presetLayout('even-horizontal', ids)! });
const stacked = (...ids: string[]): PaneLayout => ({ root: presetLayout('even-vertical', ids)! });
const widthOf = (l: PaneLayout | null, id: string) => rects(l).find((r) => r.id === id)!.w;
const heightOf = (l: PaneLayout | null, id: string) => rects(l).find((r) => r.id === id)!.h;

describe('paneDemand', () => {
  it('focus outranks every state; needs-input, working and idle follow', () => {
    const s = states({ a: 'needs-input', b: 'working', c: 'stalled', d: 'ready', e: 'disconnected' });
    expect(paneDemand('a', { focus: 'a', states: s })).toBe('focus');
    expect(paneDemand('a', { focus: 'x', states: s })).toBe('attention');
    expect(paneDemand('b', { focus: 'x', states: s })).toBe('busy');
    expect(paneDemand('c', { focus: 'x', states: s })).toBe('busy');
    expect(paneDemand('d', { focus: 'x', states: s })).toBe('idle');
    expect(paneDemand('e', { focus: 'x', states: s })).toBe('idle');
  });

  it('a pane with no known state is busy, never shrunk', () => {
    expect(paneDemand('z', { focus: 'x', states: new Map() })).toBe('busy');
  });
});

describe('autoSizeLayout', () => {
  it('the focused pane is large beside a working one (60-70%)', () => {
    const l = autoSizeLayout(sideBySide('a', 'b'), { focus: 'a', states: states({ a: 'working', b: 'working' }), area });
    expect(widthOf(l, 'a')).toBeGreaterThanOrEqual(0.6);
    expect(widthOf(l, 'a')).toBeLessThanOrEqual(0.7);
  });

  it('focus follows: moving it swaps who is large', () => {
    const s = states({ a: 'working', b: 'working' });
    const one = autoSizeLayout(sideBySide('a', 'b'), { focus: 'a', states: s, area });
    const two = autoSizeLayout(sideBySide('a', 'b'), { focus: 'b', states: s, area });
    expect(widthOf(one, 'a')).toBeCloseTo(widthOf(two, 'b'), 9);
  });

  it('a pane that needs input grows past a working one, and focus stays large', () => {
    const l = autoSizeLayout(sideBySide('f', 'n', 'w'), {
      focus: 'f', states: states({ f: 'working', n: 'needs-input', w: 'working' }), area
    });
    expect(widthOf(l, 'n')).toBeGreaterThan(widthOf(l, 'w'));
    expect(widthOf(l, 'f')).toBeGreaterThan(widthOf(l, 'n'));
  });

  it('an idle pane shrinks to a strip of fixed pixels', () => {
    const l = autoSizeLayout(stacked('f', 'idle'), { focus: 'f', states: states({ f: 'working', idle: 'ready' }), area });
    expect(heightOf(l, 'idle') * area.h).toBeCloseTo(STRIP_PX.v, 6);
    const side = autoSizeLayout(sideBySide('f', 'idle'), { focus: 'f', states: states({ idle: 'disconnected' }), area });
    expect(widthOf(side, 'idle') * area.w).toBeCloseTo(STRIP_PX.h, 6);
  });

  it('a column across the split is as wide as its most demanding pane', () => {
    // f | [n / i]: the right column holds a needs-input pane, so it is wide; its idle pane is a strip.
    let l: PaneLayout = splitPane(null, 'f', 'n', { dir: 'h' });
    l = splitPane(l, 'n', 'i', { dir: 'v' });
    const out = autoSizeLayout(l, { focus: 'f', states: states({ n: 'needs-input', i: 'ready' }), area });
    expect(widthOf(out, 'n')).toBeCloseTo(4 / 10, 6);
    expect(heightOf(out, 'i') * area.h).toBeCloseTo(STRIP_PX.v, 6);
  });

  it('only strips: they share the room as they are', () => {
    const l = autoSizeLayout(stacked('a', 'b'), { focus: null, states: states({ a: 'ready', b: 'ready' }), area });
    expect(heightOf(l, 'a')).toBeCloseTo(0.5, 9);
  });

  it('a pinned split keeps its sizes; the splits inside it are still sized', () => {
    let l: PaneLayout = splitPane(null, 'a', 'b', { dir: 'h' });
    l = splitPane(l, 'b', 'c', { dir: 'v' });
    l = moveBorder(l, [], 0, 0.3); // the user dragged the outer border
    const out = autoSizeLayout(l, { focus: 'a', states: states({ b: 'working', c: 'ready' }), area });
    expect(widthOf(out, 'a')).toBeCloseTo(0.3, 9);
    expect(heightOf(out, 'c') * area.h).toBeCloseTo(STRIP_PX.v, 6);
  });

  it('keeps the tree: the drawn layout has the same shape and handles paths', () => {
    const l = sideBySide('a', 'b', 'c');
    const out = autoSizeLayout(l, { focus: 'b', states: new Map(), area })!;
    expect(out.root.kind).toBe('split');
    expect(rects(out).map((r) => r.id)).toEqual(['a', 'b', 'c']);
    const total = rects(out).reduce((s, r) => s + r.w, 0);
    expect(total).toBeCloseTo(1, 9);
  });

  it('strips are squeezed when there are too many for the room', () => {
    const ids = ['f', 'a', 'b', 'c', 'd', 'e', 'g', 'h'];
    const s = states(Object.fromEntries(ids.map((id) => [id, 'ready' as ActivityState])));
    const out = autoSizeLayout(sideBySide(...ids), { focus: 'f', states: s, area: { w: 1000, h: 500 } });
    expect(widthOf(out, 'f')).toBeGreaterThanOrEqual(0.4 - 1e-9);
  });

  it('no area yet: a default window is assumed', () => {
    const out = autoSizeLayout(sideBySide('a', 'b'), { focus: 'a', states: new Map() });
    expect(widthOf(out, 'a')).toBeGreaterThan(0.5);
  });
});

describe('sharesFor', () => {
  it('never gives a pane less than MIN_SHARE, and sums to 1', () => {
    const shares = sharesFor([{ px: 1, w: 0 }, { px: 0, w: 100 }], 1000);
    expect(shares[0]).toBeGreaterThanOrEqual(0.05 - 1e-9);
    expect(shares.reduce((a, b) => a + b, 0)).toBeCloseTo(1, 9);
  });
});

describe('pins', () => {
  it('pinSplit stores what was on screen; unpinSplit hands it back; both persist', () => {
    const l = pinSplit(sideBySide('a', 'b'), [], [0.25, 0.75]);
    expect(l.root.kind === 'split' && l.root.pinned).toBe(true);
    const back = parsePaneLayout(JSON.parse(JSON.stringify(l)))!;
    expect(back.root.kind === 'split' && back.root.pinned).toBe(true);
    expect(widthOf(back, 'a')).toBeCloseTo(0.25, 9);
    const free = unpinSplit(back, []);
    expect(free.root.kind === 'split' && free.root.pinned).toBeFalsy();
  });

  it('pinSplit refuses sizes of the wrong length', () => {
    const l = sideBySide('a', 'b');
    expect(pinSplit(l, [], [1])).toBe(l);
  });
});

describe('paneMode', () => {
  it('focused is always live', () => {
    expect(paneMode({ w: 0.01, h: 0.01 }, area, true)).toBe('live');
  });

  it('small is text, very small is a strip, large is live', () => {
    expect(paneMode({ w: 0.5, h: 0.5 }, area, false)).toBe('live');
    expect(paneMode({ w: (TEXT_MAX_PX.w - 10) / area.w, h: 0.5 }, area, false)).toBe('text');
    expect(paneMode({ w: 0.5, h: STRIP_PX.v / area.h }, area, false)).toBe('strip');
  });

  it('a desktop of twelve panes keeps most of them off xterm', () => {
    const ids = Array.from({ length: 12 }, (_, i) => `p${i}`);
    const l: PaneLayout = { root: presetLayout('tiled', ids)! };
    const out = autoSizeLayout(l, { focus: 'p0', states: new Map(), area });
    const modes = paneModes(out, area, 'p0');
    const live = [...modes.values()].filter((m) => m === 'live').length;
    expect(live).toBeLessThanOrEqual(4);
    expect(modes.get('p0')).toBe('live');
  });
});

describe('a live pane (a web page) keeps a live size', () => {
  const small: PaneArea = { w: 1100, h: 600 };

  it('beside a focused pane and a busy one it is given at least LIVE_MIN_PX, and is drawn live', () => {
    // Weighted alone it would get 3/12 of 1100px = 275px: drawn as text, its page parked.
    const l = autoSizeLayout(sideBySide('f', 'w', 'page'), {
      focus: 'f', states: states({ f: 'working', w: 'working' }), area: small, live: new Set(['page'])
    });
    expect(widthOf(l, 'page') * small.w).toBeGreaterThanOrEqual(LIVE_MIN_PX.h - 1e-6);
    expect(paneModes(l, small, 'f').get('page')).toBe('live');
    // The focused pane is still the largest.
    expect(widthOf(l, 'f')).toBeGreaterThan(widthOf(l, 'page'));
  });

  it('stacked, it keeps a live height', () => {
    const l = autoSizeLayout(stacked('f', 'w', 'x', 'page'), {
      focus: 'f', states: states({ f: 'working' }), area: { w: 900, h: 500 }, live: new Set(['page'])
    });
    expect(heightOf(l, 'page') * 500).toBeGreaterThanOrEqual(LIVE_MIN_PX.v - 1e-6);
  });

  it('a column holding a page is as wide as the page needs', () => {
    let l: PaneLayout = splitPane(null, 'f', 'w', { dir: 'h' });
    l = splitPane(l, 'w', 'page', { dir: 'v' });
    const out = autoSizeLayout(l, { focus: 'f', states: states({}), area: { w: 700, h: 800 }, live: new Set(['page']) });
    expect(widthOf(out, 'page') * 700).toBeGreaterThanOrEqual(LIVE_MIN_PX.h - 1e-6);
  });

  it('a window too small for its pages is sized as before, never squeezed to nothing', () => {
    const pages = new Set(['a', 'b', 'c']);
    const l = autoSizeLayout(sideBySide('a', 'b', 'c'), { focus: 'a', states: states({}), area: { w: 600, h: 400 }, live: pages });
    const plain = autoSizeLayout(sideBySide('a', 'b', 'c'), { focus: 'a', states: states({}), area: { w: 600, h: 400 } });
    expect(rects(l)).toEqual(rects(plain));
  });
});

describe('a command beside its peeled-out panel keeps a live pane', () => {
  const two = { root: { kind: 'split', dir: 'h', sizes: [0.5, 0.5], children: [{ kind: 'leaf', id: 'cmd' }, { kind: 'leaf', id: 'panel' }] } };

  it('though it is idle, it is not shrunk to a strip saying Idle', () => {
    const drawn = autoSizeLayout(two as PaneLayout, {
      focus: 'panel', states: new Map<string, ActivityState>([['cmd', 'ready']]), keep: new Set(['cmd'])
    });
    const cmd = rects(drawn).find((r) => r.id === 'cmd')!;
    expect(paneMode(cmd, null, false)).toBe('live');
  });
});
