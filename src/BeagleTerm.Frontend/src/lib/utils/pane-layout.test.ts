import { describe, expect, it } from 'vitest';
import {
  applyPreset, describeLayout, handles, heirOf, leaves, MAX_PANES, moveBorder, neighbor, parsePaneLayout, presetLayout,
  prunePanes, rects, removePane, replacePane, resizePane, setPaneShare, splitPane, swapPanes, tiledGrid, toggleZoom,
  type LayoutPreset, type PaneLayout, type PaneRect
} from './pane-layout';

const ids = (n: number) => Array.from({ length: n }, (_, i) => `p${i + 1}`);
const layoutOf = (preset: LayoutPreset, n: number): PaneLayout => ({ root: presetLayout(preset, ids(n))! });
const close = (a: number, b: number) => Math.abs(a - b) < 1e-9;

/** Every box inside the window, none overlapping, together covering it exactly. */
function expectTiling(boxes: PaneRect[]) {
  const area = boxes.reduce((s, r) => s + r.w * r.h, 0);
  expect(area).toBeCloseTo(1, 9);
  for (const r of boxes) {
    expect(r.x).toBeGreaterThanOrEqual(-1e-9);
    expect(r.y).toBeGreaterThanOrEqual(-1e-9);
    expect(r.x + r.w).toBeLessThanOrEqual(1 + 1e-9);
    expect(r.y + r.h).toBeLessThanOrEqual(1 + 1e-9);
  }
  for (let i = 0; i < boxes.length; i++)
    for (let j = i + 1; j < boxes.length; j++) {
      const a = boxes[i], b = boxes[j];
      const ox = Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x);
      const oy = Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y);
      expect(ox > 1e-9 && oy > 1e-9, `${a.id} overlaps ${b.id}`).toBe(false);
    }
}

describe('tmux layouts, 1..12 panes', () => {
  const presets: LayoutPreset[] = ['tiled', 'even-horizontal', 'even-vertical', 'main-vertical', 'main-horizontal'];
  for (const preset of presets) {
    for (let n = 1; n <= MAX_PANES; n++) {
      it(`${preset} with ${n}`, () => {
        const layout = layoutOf(preset, n);
        expect(leaves(layout.root)).toEqual(ids(n));
        const boxes = rects(layout);
        expect(boxes).toHaveLength(n);
        expectTiling(boxes);
      });
    }
  }

  it('tiled follows tmux: rows grow first', () => {
    expect(tiledGrid(1)).toEqual({ rows: 1, cols: 1 });
    expect(tiledGrid(2)).toEqual({ rows: 2, cols: 1 });
    expect(tiledGrid(3)).toEqual({ rows: 2, cols: 2 });
    expect(tiledGrid(6)).toEqual({ rows: 3, cols: 2 });
    expect(tiledGrid(7)).toEqual({ rows: 3, cols: 3 });
    expect(tiledGrid(12)).toEqual({ rows: 4, cols: 3 });
  });

  it('tiled with 6 is a 3x2 grid of equal boxes', () => {
    const boxes = rects(layoutOf('tiled', 6));
    for (const r of boxes) {
      expect(close(r.w, 1 / 2)).toBe(true);
      expect(close(r.h, 1 / 3)).toBe(true);
    }
  });

  it('even-horizontal is side by side, even-vertical stacked', () => {
    const h = rects(layoutOf('even-horizontal', 4));
    expect(h.every((r) => close(r.w, 0.25) && close(r.h, 1))).toBe(true);
    const v = rects(layoutOf('even-vertical', 4));
    expect(v.every((r) => close(r.h, 0.25) && close(r.w, 1))).toBe(true);
  });

  it('main-vertical puts the first pane on the left, the rest stacked on the right', () => {
    const [main, ...rest] = rects(layoutOf('main-vertical', 4));
    expect(main).toMatchObject({ id: 'p1', x: 0, y: 0, h: 1 });
    expect(close(main.w, 0.5)).toBe(true);
    expect(rest.every((r) => close(r.x, 0.5) && close(r.h, 1 / 3))).toBe(true);
  });

  it('main-horizontal puts the first pane on top', () => {
    const [main, ...rest] = rects({ root: presetLayout('main-horizontal', ids(3), 0.7)! });
    expect(close(main.h, 0.7)).toBe(true);
    expect(rest.every((r) => close(r.y, 0.7) && close(r.w, 0.5))).toBe(true);
  });
});

describe('split-window', () => {
  it('starts a layout from a target that has none', () => {
    const l = splitPane(null, 'a', 'b', { dir: 'h' });
    expect(describeLayout(l.root)).toBe('{a,b}');
  });

  it('-v (default) stacks, -b puts the new pane first, -p sizes it', () => {
    const l = splitPane(null, 'a', 'b', { before: true, share: 0.3 });
    expect(describeLayout(l.root)).toBe('[b,a]');
    const [b, a] = rects(l);
    expect(close(b.h, 0.3)).toBe(true);
    expect(close(a.h, 0.7)).toBe(true);
  });

  it('a same-direction split adds a sibling and takes its space from the target only', () => {
    let l = splitPane(null, 'a', 'b', { dir: 'h' });
    l = splitPane(l, 'b', 'c', { dir: 'h' });
    expect(describeLayout(l.root)).toBe('{a,b,c}');
    const r = rects(l);
    expect(close(r[0].w, 0.5)).toBe(true);
    expect(close(r[1].w, 0.25)).toBe(true);
    expect(close(r[2].w, 0.25)).toBe(true);
  });

  it('a cross split nests', () => {
    let l = splitPane(null, 'a', 'b', { dir: 'h' });
    l = splitPane(l, 'a', 'c', { dir: 'v' });
    expect(describeLayout(l.root)).toBe('{[a,c],b}');
  });

  it('-f splits the whole window', () => {
    let l = splitPane(null, 'a', 'b', { dir: 'h' });
    l = splitPane(l, 'a', 'c', { dir: 'v', full: true });
    expect(describeLayout(l.root)).toBe('[{a,b},c]');
  });

  it('is a no-op for a pane already in the layout', () => {
    const l = splitPane(null, 'a', 'b');
    expect(splitPane(l, 'a', 'b')).toBe(l);
  });

  it('six splits then tiled is the fleet grid', () => {
    let l: PaneLayout | null = null;
    let last = 'leader';
    for (const h of ['b1', 'b2', 'b3', 'b4', 'b5', 'b6']) {
      l = splitPane(l, last, h);
      last = h;
    }
    l = applyPreset(l, 'tiled')!;
    expect(leaves(l.root)).toEqual(['leader', 'b1', 'b2', 'b3', 'b4', 'b5', 'b6']);
    expectTiling(rects(l));
    expect(rects(l)).toHaveLength(7);
  });
});

describe('changing a layout', () => {
  it('remove gives the space to the neighbours and collapses single-child splits', () => {
    let l: PaneLayout | null = layoutOf('main-vertical', 3);
    l = removePane(l, 'p2');
    expect(describeLayout(l!.root)).toBe('{p1,p3}');
    l = removePane(l, 'p1');
    expect(describeLayout(l!.root)).toBe('p3');
    expect(removePane(l, 'p3')).toBeNull();
  });

  it('prune keeps only live processes and clears a zoom on a gone pane', () => {
    const l = toggleZoom(layoutOf('tiled', 4), 'p2');
    const pruned = prunePanes(l, (id) => id !== 'p2');
    expect(leaves(pruned!.root)).toEqual(['p1', 'p3', 'p4']);
    expect(pruned!.zoomed).toBeNull();
  });

  it('swap exchanges places', () => {
    const l = swapPanes(layoutOf('even-horizontal', 3), 'p1', 'p3');
    expect(leaves(l.root)).toEqual(['p3', 'p2', 'p1']);
  });

  it('replace keeps the place (respawn-pane)', () => {
    const l = replacePane(layoutOf('even-horizontal', 2), 'p2', 'q');
    expect(leaves(l.root)).toEqual(['p1', 'q']);
  });

  it('zoom shows one pane alone and no handles; again unzooms', () => {
    let l = toggleZoom(layoutOf('tiled', 4), 'p3');
    expect(rects(l)).toEqual([{ id: 'p3', x: 0, y: 0, w: 1, h: 1 }]);
    expect(handles(l)).toEqual([]);
    l = toggleZoom(l, 'p3');
    expect(rects(l)).toHaveLength(4);
  });

  it('moveBorder clamps so no pane vanishes', () => {
    const l = moveBorder(layoutOf('even-horizontal', 2), [], 0, 0);
    expect(rects(l)[0].w).toBeCloseTo(0.05, 9);
    const m = moveBorder(layoutOf('even-horizontal', 2), [], 0, 0.7);
    expect(rects(m)[0].w).toBeCloseTo(0.7, 9);
  });

  it('resize-pane -R grows a pane; on the last pane it moves the left border', () => {
    const l = resizePane(layoutOf('even-horizontal', 2), 'p1', 'R', 0.1);
    expect(rects(l)[0].w).toBeCloseTo(0.6, 9);
    const m = resizePane(layoutOf('even-horizontal', 2), 'p2', 'R', 0.1);
    expect(rects(m)[1].w).toBeCloseTo(0.4, 9);
  });

  it('resize-pane -x sets a width share', () => {
    const l = setPaneShare(layoutOf('even-horizontal', 3), 'p3', 'h', 0.5);
    expect(rects(l)[2].w).toBeCloseTo(0.5, 9);
    expectTiling(rects(l));
  });

  it('handles sit on the borders', () => {
    const hs = handles(layoutOf('even-horizontal', 3));
    expect(hs.map((h) => h.x)).toEqual([1 / 3, 2 / 3].map((x) => expect.closeTo(x, 9)));
  });
});

describe('select-pane -L/-R/-U/-D', () => {
  it('moves to the neighbour sharing the most border, wrapping at the edges', () => {
    const l = layoutOf('tiled', 4); // [ {p1,p2}, {p3,p4} ]
    expect(neighbor(l, 'p1', 'R')).toBe('p2');
    expect(neighbor(l, 'p1', 'D')).toBe('p3');
    expect(neighbor(l, 'p4', 'U')).toBe('p2');
    expect(neighbor(l, 'p2', 'R')).toBe('p1');
    expect(neighbor(l, 'p1', 'U')).toBe('p3');
  });
});

describe('persistence', () => {
  it('round-trips', () => {
    const l = toggleZoom(layoutOf('main-vertical', 4), 'p2');
    expect(parsePaneLayout(JSON.parse(JSON.stringify(l)))).toEqual(l);
  });

  it('rejects malformed input instead of throwing', () => {
    expect(parsePaneLayout(null)).toBeNull();
    expect(parsePaneLayout({ root: { kind: 'leaf' } })).toBeNull();
    expect(parsePaneLayout({ root: { kind: 'split', dir: 'x', children: [] } })).toBeNull();
    // A duplicate id is dropped; bad sizes become even.
    const l = parsePaneLayout({ root: { kind: 'split', dir: 'h', children: [{ kind: 'leaf', id: 'a' }, { kind: 'leaf', id: 'a' }, { kind: 'leaf', id: 'b' }], sizes: [-1, 'x', 3] } });
    expect(leaves(l!.root)).toEqual(['a', 'b']);
    expect(rects(l).every((r) => close(r.w, 0.5))).toBe(true);
  });
});

describe('heirOf — who takes a closed pane\'s place', () => {
  it('is the pane before it in its split, else the one after', () => {
    const l = layoutOf('even-horizontal', 3);
    expect(heirOf(l, 'p3')).toBe('p2');
    expect(heirOf(l, 'p2')).toBe('p1');
    expect(heirOf(l, 'p1')).toBe('p2');
  });

  it('a sibling subtree hands over its nearest pane', () => {
    // p1 | (p2 / p3): closing p1 hands to p2, the first pane of the column beside it.
    let l = splitPane(null, 'p1', 'p2', { dir: 'h' });
    l = splitPane(l, 'p2', 'p3', { dir: 'v' });
    expect(heirOf(l, 'p1')).toBe('p2');
    // (p1 / p2) | p3: closing p3 hands to p2, the last pane of the column before it.
    let m = splitPane(null, 'p1', 'p3', { dir: 'h' });
    m = splitPane(m, 'p1', 'p2', { dir: 'v' });
    expect(heirOf(m, 'p3')).toBe('p2');
  });

  it('is null for a pane the layout does not hold, or no layout', () => {
    expect(heirOf(layoutOf('tiled', 2), 'nope')).toBeNull();
    expect(heirOf(null, 'p1')).toBeNull();
  });
});
