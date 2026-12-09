/**
 * The pane layout of a desktop: which of its processes are shown at once, and where.
 *
 * A layout is a tree, as tmux's is. A leaf is one desktop process; a split lays its children side by
 * side (`h`, tmux `split-window -h`, left to right) or stacked (`v`, the default, top to bottom), and
 * `sizes` are their shares of the split (fractions summing to 1). The five tmux layouts
 * (`select-layout`) are trees built from a list of panes. Everything here is pure: the desktop store
 * holds a layout per desktop and persists it with the desktop's attachments (kind `panes`), and
 * Terminal.svelte renders `rects` — one absolutely positioned box per pane, so a reflow moves boxes
 * and never remounts a terminal.
 *
 * See docs/design/live-panes/TMUX-LAYOUT.md.
 */

export type SplitDir = 'h' | 'v';

export type PaneNode =
  | { kind: 'leaf'; id: string }
  | {
      kind: 'split'; dir: SplitDir; children: PaneNode[]; sizes: number[];
      /**
       * The user (or a program's resize-pane) sized this split by hand: its `sizes` are kept as they
       * are. An unpinned split is sized from focus and activity at render time (pane-sizing.ts), and
       * its stored `sizes` are only the starting point for a drag.
       */
      pinned?: boolean;
    };

export type LayoutPreset = 'tiled' | 'even-horizontal' | 'even-vertical' | 'main-vertical' | 'main-horizontal';

export const LAYOUT_PRESETS: readonly LayoutPreset[] = [
  'even-horizontal', 'even-vertical', 'main-horizontal', 'main-vertical', 'tiled'
];

export interface PaneLayout {
  root: PaneNode;
  /** A pane shown alone over the whole area (tmux `resize-pane -Z`); the tree is kept. */
  zoomed?: string | null;
}

/** Panes a layout holds at most; past this a new pane is a taskbar tab, not a pane. */
export const MAX_PANES = 12;

/** The smallest share a pane may be given, so a drag can never make one disappear. */
export const MIN_SHARE = 0.05;

/** A pane's box, as fractions (0..1) of the panes area. */
export interface PaneRect {
  id: string;
  x: number;
  y: number;
  w: number;
  h: number;
}

/** The border between `index` and `index + 1` of the split at `path`: what a resize handle drags. */
export interface PaneHandle {
  path: number[];
  index: number;
  dir: SplitDir;
  /** The border's position: a vertical line at `x` (dir h) or a horizontal one at `y` (dir v). */
  x: number;
  y: number;
  w: number;
  h: number;
  /** The split's own box, which a drag position is measured against. */
  parent: { x: number; y: number; w: number; h: number };
}

const leaf = (id: string): PaneNode => ({ kind: 'leaf', id });

function split(dir: SplitDir, children: PaneNode[], sizes?: number[]): PaneNode {
  if (children.length === 1) return children[0];
  return { kind: 'split', dir, children, sizes: normalizeSizes(sizes ?? children.map(() => 1), children.length) };
}

function normalizeSizes(sizes: number[], n: number): number[] {
  const clean = Array.from({ length: n }, (_, i) => {
    const s = sizes[i];
    return typeof s === 'number' && Number.isFinite(s) && s > 0 ? s : 1 / n;
  });
  const total = clean.reduce((a, b) => a + b, 0);
  return clean.map((s) => s / total);
}

// --- Reading ---------------------------------------------------------------------------------

/** The panes in reading order (left to right, top to bottom within each split). */
export function leaves(node: PaneNode | null | undefined): string[] {
  if (!node) return [];
  if (node.kind === 'leaf') return [node.id];
  return node.children.flatMap(leaves);
}

export function hasPane(layout: PaneLayout | null | undefined, id: string): boolean {
  return !!layout && leaves(layout.root).includes(id);
}

/** Each pane's box. A zoomed layout shows its zoomed pane alone. */
export function rects(layout: PaneLayout | null | undefined): PaneRect[] {
  if (!layout) return [];
  if (layout.zoomed && hasPane(layout, layout.zoomed)) return [{ id: layout.zoomed, x: 0, y: 0, w: 1, h: 1 }];
  const out: PaneRect[] = [];
  const walk = (node: PaneNode, x: number, y: number, w: number, h: number) => {
    if (node.kind === 'leaf') {
      out.push({ id: node.id, x, y, w, h });
      return;
    }
    let offset = 0;
    node.children.forEach((child, i) => {
      const share = node.sizes[i];
      if (node.dir === 'h') walk(child, x + offset * w, y, share * w, h);
      else walk(child, x, y + offset * h, w, share * h);
      offset += share;
    });
  };
  walk(layout.root, 0, 0, 1, 1);
  return out;
}

/** The borders a user can drag. None while a pane is zoomed. */
export function handles(layout: PaneLayout | null | undefined): PaneHandle[] {
  if (!layout || (layout.zoomed && hasPane(layout, layout.zoomed))) return [];
  const out: PaneHandle[] = [];
  const walk = (node: PaneNode, path: number[], x: number, y: number, w: number, h: number) => {
    if (node.kind === 'leaf') return;
    let offset = 0;
    node.children.forEach((child, i) => {
      const share = node.sizes[i];
      const cx = node.dir === 'h' ? x + offset * w : x;
      const cy = node.dir === 'v' ? y + offset * h : y;
      const cw = node.dir === 'h' ? share * w : w;
      const ch = node.dir === 'v' ? share * h : h;
      walk(child, [...path, i], cx, cy, cw, ch);
      offset += share;
      if (i < node.children.length - 1) {
        out.push(node.dir === 'h'
          ? { path, index: i, dir: 'h', x: x + offset * w, y, w: 0, h, parent: { x, y, w, h } }
          : { path, index: i, dir: 'v', x, y: y + offset * h, w, h: 0, parent: { x, y, w, h } });
      }
    });
  };
  walk(layout.root, [], 0, 0, 1, 1);
  return out;
}

// --- Building --------------------------------------------------------------------------------

/** tmux's tiled grid: rows grow first, then columns (`layout_set_tiled`). */
export function tiledGrid(n: number): { rows: number; cols: number } {
  let rows = 1;
  let cols = 1;
  while (rows * cols < n) {
    rows++;
    if (rows * cols < n) cols++;
  }
  return { rows, cols };
}

/**
 * A tmux layout over `ids` (in order; the first is the main pane of the main-* layouts).
 * `mainShare` is the main pane's share of the window (tmux's main-pane-width / -height), 0.5 when
 * not given.
 */
export function presetLayout(preset: LayoutPreset, ids: readonly string[], mainShare = 0.5): PaneNode | null {
  if (ids.length === 0) return null;
  if (ids.length === 1) return leaf(ids[0]);
  const main = clampShare(mainShare);
  switch (preset) {
    case 'even-horizontal':
      return split('h', ids.map(leaf));
    case 'even-vertical':
      return split('v', ids.map(leaf));
    case 'main-vertical':
      return split('h', [leaf(ids[0]), split('v', ids.slice(1).map(leaf))], [main, 1 - main]);
    case 'main-horizontal':
      return split('v', [leaf(ids[0]), split('h', ids.slice(1).map(leaf))], [main, 1 - main]);
    case 'tiled': {
      const { cols } = tiledGrid(ids.length);
      const rows: PaneNode[] = [];
      for (let i = 0; i < ids.length; i += cols) rows.push(split('h', ids.slice(i, i + cols).map(leaf)));
      return split('v', rows);
    }
  }
}

export function isPreset(name: string): name is LayoutPreset {
  return (LAYOUT_PRESETS as readonly string[]).includes(name);
}

function clampShare(share: number): number {
  return Number.isFinite(share) ? Math.min(1 - MIN_SHARE, Math.max(MIN_SHARE, share)) : 0.5;
}

// --- Changing --------------------------------------------------------------------------------

export interface SplitOptions {
  /** `h`: the new pane beside the target (tmux -h); `v`: below it (the default). */
  dir?: SplitDir;
  /** Put the new pane before (left of / above) the target (tmux -b). */
  before?: boolean;
  /** The new pane's share of the space the target had, 0..1 (tmux -p / -l). Default half. */
  share?: number;
  /** Split the whole window rather than the target pane (tmux -f). */
  full?: boolean;
}

/**
 * Adds `newId` by splitting `targetId` (or the whole window with `full`). A target that is not in
 * the layout — or no layout at all — starts a layout of the two. Returns the layout unchanged when
 * `newId` is already in it.
 */
export function splitPane(layout: PaneLayout | null | undefined, targetId: string, newId: string,
  opts: SplitOptions = {}): PaneLayout {
  const dir = opts.dir ?? 'v';
  const share = clampShare(opts.share ?? 0.5);
  const fresh = leaf(newId);
  const pair = (target: PaneNode): PaneNode => opts.before
    ? split(dir, [fresh, target], [share, 1 - share])
    : split(dir, [target, fresh], [1 - share, share]);

  if (!layout || !hasPane(layout, targetId)) {
    if (layout && hasPane(layout, newId)) return layout;
    const base = layout ? layout.root : leaf(targetId);
    return { root: pair(base), zoomed: null };
  }
  if (hasPane(layout, newId)) return layout;
  if (opts.full) return { root: pair(layout.root), zoomed: null };

  const replace = (node: PaneNode): PaneNode => {
    if (node.kind === 'leaf') return node.id === targetId ? pair(node) : node;
    // Same direction as the parent: the new pane becomes a sibling, taking its share from the target.
    const at = node.children.findIndex((c) => c.kind === 'leaf' && c.id === targetId);
    if (at >= 0 && node.dir === dir) {
      const children = [...node.children];
      const sizes = [...node.sizes];
      const targetShare = sizes[at];
      const insertAt = opts.before ? at : at + 1;
      children.splice(insertAt, 0, fresh);
      sizes.splice(at, 1, ...(opts.before
        ? [targetShare * share, targetShare * (1 - share)]
        : [targetShare * (1 - share), targetShare * share]));
      return { ...node, children, sizes: normalizeSizes(sizes, children.length) };
    }
    return { ...node, children: node.children.map(replace) };
  };
  return { root: replace(layout.root), zoomed: null };
}

/** Takes a pane out; its space goes to its neighbours. Null when nothing is left. */
export function removePane(layout: PaneLayout | null | undefined, id: string): PaneLayout | null {
  if (!layout) return null;
  const remove = (node: PaneNode): PaneNode | null => {
    if (node.kind === 'leaf') return node.id === id ? null : node;
    const children: PaneNode[] = [];
    const sizes: number[] = [];
    node.children.forEach((c, i) => {
      const kept = remove(c);
      if (kept) {
        children.push(kept);
        sizes.push(node.sizes[i]);
      }
    });
    if (children.length === 0) return null;
    if (children.length === 1) return children[0];
    return { ...node, children, sizes: normalizeSizes(sizes, children.length) };
  };
  const root = remove(layout.root);
  if (!root) return null;
  return { root, zoomed: layout.zoomed === id ? null : layout.zoomed ?? null };
}

/** Keeps only the panes `exists` accepts. */
export function prunePanes(layout: PaneLayout | null | undefined, exists: (id: string) => boolean): PaneLayout | null {
  let out: PaneLayout | null = layout ?? null;
  for (const id of leaves(layout?.root)) if (!exists(id)) out = removePane(out, id);
  return out;
}

/** Exchanges two panes' places (tmux swap-pane). */
export function swapPanes(layout: PaneLayout, a: string, b: string): PaneLayout {
  if (a === b || !hasPane(layout, a) || !hasPane(layout, b)) return layout;
  const swap = (node: PaneNode): PaneNode => {
    if (node.kind === 'leaf') return node.id === a ? leaf(b) : node.id === b ? leaf(a) : node;
    return { ...node, children: node.children.map(swap) };
  };
  const zoomed = layout.zoomed === a ? b : layout.zoomed === b ? a : layout.zoomed ?? null;
  return { root: swap(layout.root), zoomed };
}

/** Replaces one pane's process with another in place (respawn-pane). */
export function replacePane(layout: PaneLayout, oldId: string, newId: string): PaneLayout {
  if (!hasPane(layout, oldId) || hasPane(layout, newId)) return layout;
  const swap = (node: PaneNode): PaneNode =>
    node.kind === 'leaf' ? (node.id === oldId ? leaf(newId) : node) : { ...node, children: node.children.map(swap) };
  return { root: swap(layout.root), zoomed: layout.zoomed === oldId ? newId : layout.zoomed ?? null };
}

/** Re-lays the same panes, in their current order, as a tmux layout. */
export function applyPreset(layout: PaneLayout | null | undefined, preset: LayoutPreset, mainShare?: number): PaneLayout | null {
  const root = presetLayout(preset, leaves(layout?.root), mainShare);
  return root ? { root, zoomed: null } : null;
}

export function toggleZoom(layout: PaneLayout, id: string): PaneLayout {
  if (!hasPane(layout, id)) return layout;
  return { ...layout, zoomed: layout.zoomed === id ? null : id };
}

function nodeAt(root: PaneNode, path: number[]): PaneNode | null {
  let node: PaneNode = root;
  for (const i of path) {
    if (node.kind !== 'split' || !node.children[i]) return null;
    node = node.children[i];
  }
  return node;
}

function withNodeAt(root: PaneNode, path: number[], update: (n: PaneNode) => PaneNode): PaneNode {
  if (path.length === 0) return update(root);
  if (root.kind !== 'split') return root;
  const [head, ...rest] = path;
  return { ...root, children: root.children.map((c, i) => (i === head ? withNodeAt(c, rest, update) : c)) };
}

/**
 * Moves the border after child `index` of the split at `path` to `position`, a fraction of that
 * split's own length measured from its start. Both neighbours keep at least MIN_SHARE.
 */
export function moveBorder(layout: PaneLayout, path: number[], index: number, position: number): PaneLayout {
  const node = nodeAt(layout.root, path);
  if (!node || node.kind !== 'split' || index < 0 || index >= node.children.length - 1) return layout;
  const before = node.sizes.slice(0, index).reduce((a, b) => a + b, 0);
  const pairTotal = node.sizes[index] + node.sizes[index + 1];
  const lo = before + MIN_SHARE;
  const hi = before + pairTotal - MIN_SHARE;
  if (lo > hi || !Number.isFinite(position)) return layout;
  const at = Math.min(hi, Math.max(lo, position));
  const sizes = [...node.sizes];
  sizes[index] = at - before;
  sizes[index + 1] = pairTotal - sizes[index];
  // A border someone moved stays where they put it: the split is pinned.
  return { ...layout, root: withNodeAt(layout.root, path, (n) => (n.kind === 'split' ? { ...n, sizes, pinned: true } : n)) };
}

/** The sizes of the split at `path`, or null when there is none. */
export function splitSizesAt(layout: PaneLayout, path: number[]): number[] | null {
  const node = nodeAt(layout.root, path);
  return node && node.kind === 'split' ? [...node.sizes] : null;
}

/**
 * Pins the split at `path` with `sizes` (what was on screen when a drag began): from then on it
 * keeps them, and focus and activity no longer resize it. Sizes of the wrong length are refused.
 */
export function pinSplit(layout: PaneLayout, path: number[], sizes: readonly number[]): PaneLayout {
  const node = nodeAt(layout.root, path);
  if (!node || node.kind !== 'split' || sizes.length !== node.children.length) return layout;
  const clean = normalizeSizes([...sizes], node.children.length);
  return { ...layout, root: withNodeAt(layout.root, path, (n) => (n.kind === 'split' ? { ...n, sizes: clean, pinned: true } : n)) };
}

/** Hands the split at `path` back to automatic sizing. */
export function unpinSplit(layout: PaneLayout, path: number[]): PaneLayout {
  const node = nodeAt(layout.root, path);
  if (!node || node.kind !== 'split' || !node.pinned) return layout;
  return {
    ...layout,
    root: withNodeAt(layout.root, path, (n) => {
      if (n.kind !== 'split') return n;
      return { kind: 'split', dir: n.dir, children: n.children, sizes: n.sizes };
    })
  };
}

export type Direction = 'L' | 'R' | 'U' | 'D';

/** The path to a pane's leaf, or null. */
function pathOf(node: PaneNode, id: string, path: number[] = []): number[] | null {
  if (node.kind === 'leaf') return node.id === id ? path : null;
  for (let i = 0; i < node.children.length; i++) {
    const found = pathOf(node.children[i], id, [...path, i]);
    if (found) return found;
  }
  return null;
}

/**
 * tmux resize-pane -L/-R/-U/-D: moves the pane's nearest border along that axis by `amount`, a
 * fraction of the whole window. A pane with no neighbour on that side moves its other border.
 */
export function resizePane(layout: PaneLayout, id: string, direction: Direction, amount: number): PaneLayout {
  const path = pathOf(layout.root, id);
  if (!path) return layout;
  const want: SplitDir = direction === 'L' || direction === 'R' ? 'h' : 'v';
  const sign = direction === 'R' || direction === 'D' ? 1 : -1;
  // The nearest ancestor split along that axis, and the window length it spans.
  for (let depth = path.length - 1; depth >= 0; depth--) {
    const parentPath = path.slice(0, depth);
    const parent = nodeAt(layout.root, parentPath);
    if (!parent || parent.kind !== 'split' || parent.dir !== want) continue;
    const childIndex = path[depth];
    const span = spanOf(layout.root, parentPath, want);
    const border = childIndex < parent.children.length - 1 ? childIndex : childIndex - 1;
    if (border < 0) return layout;
    const current = parent.sizes.slice(0, border + 1).reduce((a, b) => a + b, 0);
    return moveBorder(layout, parentPath, border, current + (sign * amount) / (span || 1));
  }
  return layout;
}

/** The fraction of the window a node spans along an axis. */
function spanOf(root: PaneNode, path: number[], dir: SplitDir): number {
  let node: PaneNode = root;
  let span = 1;
  for (const i of path) {
    if (node.kind !== 'split') break;
    if (node.dir === dir) span *= node.sizes[i];
    node = node.children[i];
  }
  return span;
}

/**
 * tmux resize-pane -x/-y: gives the pane `share` of the window along that axis (h: width), by
 * moving the border of its nearest ancestor split along the axis.
 */
export function setPaneShare(layout: PaneLayout, id: string, dir: SplitDir, share: number): PaneLayout {
  const rect = rects({ root: layout.root }).find((r) => r.id === id);
  if (!rect) return layout;
  const current = dir === 'h' ? rect.w : rect.h;
  const delta = clampShare(share) - current;
  if (Math.abs(delta) < 1e-6) return layout;
  const path = pathOf(layout.root, id)!;
  for (let depth = path.length - 1; depth >= 0; depth--) {
    const parent = nodeAt(layout.root, path.slice(0, depth));
    if (!parent || parent.kind !== 'split' || parent.dir !== dir) continue;
    const last = path[depth] === parent.children.length - 1;
    // Growing the last child means moving the border BEFORE it the other way.
    const direction: Direction = dir === 'h' ? (last ? 'L' : 'R') : (last ? 'U' : 'D');
    return resizePane(layout, id, direction, delta);
  }
  return layout;
}

/**
 * The pane next to `id` in a direction (tmux select-pane -L/-R/-U/-D): the neighbour sharing the
 * most border with it, wrapping to the far side of the window when there is none.
 */
export function neighbor(layout: PaneLayout, id: string, direction: Direction): string | null {
  const all = rects({ root: layout.root });
  const me = all.find((r) => r.id === id);
  if (!me) return null;
  const eps = 1e-6;
  const overlap = (a0: number, a1: number, b0: number, b1: number) => Math.max(0, Math.min(a1, b1) - Math.max(a0, b0));
  const pick = (edge: (r: PaneRect) => boolean) => {
    let best: PaneRect | null = null;
    let bestOverlap = 0;
    for (const r of all) {
      if (r.id === id || !edge(r)) continue;
      const o = direction === 'L' || direction === 'R'
        ? overlap(me.y, me.y + me.h, r.y, r.y + r.h)
        : overlap(me.x, me.x + me.w, r.x, r.x + r.w);
      if (o > bestOverlap + eps) {
        best = r;
        bestOverlap = o;
      }
    }
    return best?.id ?? null;
  };
  switch (direction) {
    case 'L': return pick((r) => Math.abs(r.x + r.w - me.x) < eps) ?? pick((r) => Math.abs(r.x + r.w - 1) < eps);
    case 'R': return pick((r) => Math.abs(r.x - (me.x + me.w)) < eps) ?? pick((r) => Math.abs(r.x) < eps);
    case 'U': return pick((r) => Math.abs(r.y + r.h - me.y) < eps) ?? pick((r) => Math.abs(r.y + r.h - 1) < eps);
    case 'D': return pick((r) => Math.abs(r.y - (me.y + me.h)) < eps) ?? pick((r) => Math.abs(r.y) < eps);
  }
}

/**
 * The pane that takes `id`'s place when it goes (`removePane` gives its space to its siblings): the
 * nearest pane of its split, preferring the one before it. Null when `id` is not a pane or is alone.
 * Closing the focused pane hands the focus here, so the layout stays on screen as it was, less one
 * pane — a focus that left the layout showed some other process alone instead.
 */
export function heirOf(layout: PaneLayout | null | undefined, id: string): string | null {
  const find = (node: PaneNode): string | null | undefined => {
    if (node.kind === 'leaf') return undefined;
    const i = node.children.findIndex((c) => c.kind === 'leaf' && c.id === id);
    if (i >= 0) {
      const before = node.children[i - 1];
      if (before) return leaves(before).at(-1) ?? null;
      const after = node.children[i + 1];
      return after ? leaves(after)[0] ?? null : null;
    }
    for (const c of node.children) {
      const found = find(c);
      if (found !== undefined) return found;
    }
    return undefined;
  };
  return layout ? find(layout.root) ?? null : null;
}

// --- Persistence -----------------------------------------------------------------------------

/** Reads a stored layout. Anything malformed, or past the bounds, is no layout — never a throw. */
export function parsePaneLayout(raw: unknown): PaneLayout | null {
  if (!raw || typeof raw !== 'object') return null;
  const seen = new Set<string>();
  let count = 0;
  const parse = (n: unknown, depth: number): PaneNode | null => {
    if (!n || typeof n !== 'object' || depth > 16) return null;
    const node = n as Record<string, unknown>;
    if (node.kind === 'leaf') {
      if (typeof node.id !== 'string' || node.id.length === 0 || node.id.length > 128 || seen.has(node.id)) return null;
      if (++count > MAX_PANES * 2) return null;
      seen.add(node.id);
      return leaf(node.id);
    }
    if (node.kind === 'split' && (node.dir === 'h' || node.dir === 'v') && Array.isArray(node.children)) {
      const children = node.children.map((c) => parse(c, depth + 1)).filter((c): c is PaneNode => c !== null);
      if (children.length === 0) return null;
      const sizes = Array.isArray(node.sizes) ? (node.sizes as unknown[]).map((s) => (typeof s === 'number' ? s : NaN)) : [];
      const intact = children.length === node.children.length;
      const built = intact ? split(node.dir, children, sizes) : split(node.dir, children);
      // A pin is kept only on a split that came back whole: its sizes are what the user set.
      return intact && node.pinned === true && built.kind === 'split' ? { ...built, pinned: true } : built;
    }
    return null;
  };
  const r = raw as Record<string, unknown>;
  const root = parse(r.root, 0);
  if (!root) return null;
  const zoomed = typeof r.zoomed === 'string' && seen.has(r.zoomed) ? r.zoomed : null;
  return { root, zoomed };
}

/** tmux's `#{window_layout}`-ish one-line description, for debugging and list-windows. */
export function describeLayout(node: PaneNode | null | undefined): string {
  if (!node) return '';
  if (node.kind === 'leaf') return node.id;
  const open = node.dir === 'h' ? '{' : '[';
  const close = node.dir === 'h' ? '}' : ']';
  return open + node.children.map(describeLayout).join(',') + close;
}
