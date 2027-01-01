/**
 * How big each live pane is drawn: sizes follow focus and activity, not only the tree.
 *
 * The tree (pane-layout.ts) says WHERE each pane is. This decides how much room each one gets, from
 * what the user is doing and what each pane is doing, in the app's one activity vocabulary
 * (activity-state.ts):
 *
 *  - the focused pane is large (about two thirds of a split beside a busy pane);
 *  - a pane in `needs-input` grows — it never takes focus, that stays the user's;
 *  - a `working` (or `stalled`) pane gets a middle share;
 *  - a `ready` or `disconnected` pane shrinks to a strip: a fixed few pixels, its title, ring and
 *    last line.
 *
 * A split the user dragged (or a program sized with `resize-pane`) is PINNED (`pinned` on the split
 * node, persisted with the layout) and keeps its sizes; only the splits inside it are still sized
 * here. Pure: no stores, no DOM — terminal/pane-sizes.svelte.ts passes the facts and the panes area's size.
 *
 * `paneMode` then says how a pane is drawn at its size: a live xterm, the daemon's screen as text
 * (below a size, so a desktop of many panes stays under WebView2's WebGL context limit), or a strip.
 */
import type { ActivityState } from './activity-state';
import { MIN_SHARE, rects, type PaneLayout, type PaneNode, type PaneRect, type SplitDir } from './pane-layout';

export interface PaneArea {
  w: number;
  h: number;
}

export interface PaneSizingInput {
  /** The focused pane (the desktop's foreground process). */
  focus: string | null;
  /** Each pane's state. A pane with none is unknown and treated as busy, never shrunk. */
  states: ReadonlyMap<string, ActivityState>;
  /** The panes area in CSS pixels. Defaults to a typical window when unknown (tests, first frame). */
  area?: PaneArea | null;
  /**
   * Panes that show nothing unless drawn live: a web page, whose glance parks the page and leaves
   * a title and an address, and a panel, which has no screen to show as text. Each is given at least `LIVE_MIN_PX` along a split, room permitting.
   */
  live?: ReadonlySet<string>;
  /**
   * Panes that are never a strip: a command beside its peeled-out panel. It is quiet while the user reads the panel,
   * and its output is what they peeled it out to see next to it.
   */
  keep?: ReadonlySet<string>;
}

/** How much room a pane asks for. */
export type PaneDemand = 'focus' | 'attention' | 'busy' | 'idle';

/** Relative weights of the panes that share the space left after strips. */
export const PANE_WEIGHT: Record<Exclude<PaneDemand, 'idle'>, number> = { focus: 6, attention: 4, busy: 3 };

/**
 * A strip's length in pixels along a split: stacked (`v`), a title row plus a last line; side by
 * side (`h`), a narrow column that still reads.
 */
export const STRIP_PX: Record<SplitDir, number> = { v: 46, h: 200 };

/** Strips never take more than this share of a split; past it they are squeezed proportionally. */
export const MAX_STRIP_SHARE = 0.6;

export const DEFAULT_AREA: PaneArea = { w: 1200, h: 800 };

/** Below either of these (and not focused) a pane shows its screen as text, not an xterm. */
export const TEXT_MAX_PX: PaneArea = { w: 340, h: 180 };

/** The least a `live` pane is given along a split: past the size a pane turns to text. */
export const LIVE_MIN_PX: Record<SplitDir, number> = { h: TEXT_MAX_PX.w + 20, v: TEXT_MAX_PX.h + 20 };

export function paneDemand(id: string, input: Pick<PaneSizingInput, 'focus' | 'states'>): PaneDemand {
  if (id === input.focus) return 'focus';
  const state = input.states.get(id);
  switch (state) {
    case 'needs-input': return 'attention';
    case 'ready':
    case 'disconnected': return 'idle';
    default: return 'busy'; // working, stalled, or unknown
  }
}

interface Demand {
  /** Fixed pixels along the axis (strips). */
  px: number;
  /** Weight for a share of what the strips leave. */
  w: number;
  /** The least it must be given, in pixels (a `live` pane). */
  min?: number;
}

function demandOf(node: PaneNode, axis: SplitDir, input: PaneSizingInput): Demand {
  if (node.kind === 'leaf') {
    const asked = paneDemand(node.id, input);
    const d = asked === 'idle' && input.keep?.has(node.id) ? 'busy' : asked;
    const min = input.live?.has(node.id) ? LIVE_MIN_PX[axis] : 0;
    return d === 'idle' ? { px: STRIP_PX[axis], w: 0, min } : { px: 0, w: PANE_WEIGHT[d], min };
  }
  const parts = node.children.map((c) => demandOf(c, axis, input));
  if (node.dir === axis) {
    // Laid out along the axis: the children's demands add up.
    return parts.reduce((a, b) => ({ px: a.px + b.px, w: a.w + b.w, min: (a.min ?? 0) + (b.min ?? 0) }),
      { px: 0, w: 0, min: 0 });
  }
  // Across the axis: the subtree is as long as its most demanding child needs.
  const w = Math.max(...parts.map((p) => p.w));
  const min = Math.max(...parts.map((p) => p.min ?? 0));
  return w > 0 ? { px: 0, w, min } : { px: Math.max(...parts.map((p) => p.px)), w: 0, min };
}

/** Shares (summing to 1) for a split's children from their demands along a length in pixels. */
export function sharesFor(demands: readonly Demand[], length: number): number[] {
  const n = demands.length;
  if (n === 0) return [];
  const len = length > 0 ? length : 1;
  const totalPx = demands.reduce((a, d) => a + d.px, 0);
  const totalW = demands.reduce((a, d) => a + d.w, 0);
  let raw: number[];
  if (totalW <= 0) {
    // Nothing but strips: there is nothing to give the room to, so they share it as they are.
    raw = totalPx > 0 ? demands.map((d) => d.px / totalPx) : demands.map(() => 1 / n);
  } else {
    const squeeze = totalPx > len * MAX_STRIP_SHARE ? (len * MAX_STRIP_SHARE) / totalPx : 1;
    const rest = len - totalPx * squeeze;
    raw = demands.map((d) => (d.px * squeeze + (rest * d.w) / totalW) / len);
  }
  return clampShares(withMinimums(raw, demands.map((d) => (d.min ?? 0) / len)));
}

/**
 * Raises each share below its minimum to it, taking the difference from the others in proportion.
 * When the minimums together leave too little for the rest, the shares are left as they were: a
 * window too small for every page is drawn as before rather than squeezed to nothing.
 */
function withMinimums(shares: number[], mins: number[]): number[] {
  if (!mins.some((m) => m > 0)) return shares;
  const fixed = new Set<number>();
  for (let pass = 0; pass < shares.length; pass++) {
    let changed = false;
    shares.forEach((s, i) => { if (!fixed.has(i) && mins[i] > 0 && s < mins[i]) { fixed.add(i); changed = true; } });
    if (!changed) break;
    const taken = [...fixed].reduce((a, i) => a + mins[i], 0);
    const restBefore = shares.reduce((a, s, i) => (fixed.has(i) ? a : a + s), 0);
    const rest = 1 - taken;
    if (rest < MIN_SHARE * (shares.length - fixed.size) || (restBefore <= 0 && fixed.size < shares.length)) return shares;
    shares = shares.map((s, i) => (fixed.has(i) ? mins[i] : restBefore > 0 ? (s / restBefore) * rest : s));
  }
  return shares;
}

/** Every share at least MIN_SHARE, the rest scaled down to keep the sum 1. */
function clampShares(shares: number[]): number[] {
  const n = shares.length;
  if (n * MIN_SHARE >= 1) return shares.map(() => 1 / n);
  const low = shares.map((s) => !(s > MIN_SHARE));
  const fixed = low.filter(Boolean).length * MIN_SHARE;
  const free = shares.reduce((a, s, i) => (low[i] ? a : a + s), 0);
  return shares.map((s, i) => (low[i] ? MIN_SHARE : (s / (free || 1)) * (1 - fixed)));
}

/**
 * The layout as it should be drawn: every unpinned split re-sized from focus and states, pinned
 * splits as they are. The tree's shape is never changed, so a handle's `path` is the same in the
 * drawn layout and the stored one.
 */
export function autoSizeLayout(layout: PaneLayout | null | undefined, input: PaneSizingInput): PaneLayout | null {
  if (!layout) return null;
  const area = input.area && input.area.w > 0 && input.area.h > 0 ? input.area : DEFAULT_AREA;
  const size = (node: PaneNode, w: number, h: number): PaneNode => {
    if (node.kind === 'leaf') return node;
    const sizes = node.pinned
      ? node.sizes
      : sharesFor(node.children.map((c) => demandOf(c, node.dir, input)), node.dir === 'h' ? w : h);
    const children = node.children.map((c, i) =>
      node.dir === 'h' ? size(c, w * sizes[i], h) : size(c, w, h * sizes[i]));
    return { ...node, sizes, children };
  };
  return { ...layout, root: size(layout.root, area.w, area.h) };
}

/** How a pane is drawn at its size. */
export type PaneMode = 'live' | 'text' | 'strip';

/** Below either of these a pane is a strip (pixels). */
export const STRIP_MAX_PX: PaneArea = { w: 220, h: 64 };
/**
 * The focused pane is always live: it takes the keyboard. Any other pane is a strip or text when
 * it is drawn small — decided from the TARGET size, never the animated one, so it does not flap
 * while a resize animates.
 */
export function paneMode(rect: Pick<PaneRect, 'w' | 'h'>, area: PaneArea | null | undefined, focused: boolean): PaneMode {
  if (focused) return 'live';
  const a = area && area.w > 0 && area.h > 0 ? area : DEFAULT_AREA;
  const w = rect.w * a.w;
  const h = rect.h * a.h;
  if (w < STRIP_MAX_PX.w || h < STRIP_MAX_PX.h) return 'strip';
  if (w < TEXT_MAX_PX.w || h < TEXT_MAX_PX.h) return 'text';
  return 'live';
}

/** Each drawn pane's mode, by id. A pane a zoom hides is left live (it stays mounted, hidden). */
export function paneModes(layout: PaneLayout | null | undefined, area: PaneArea | null | undefined,
  focus: string | null): Map<string, PaneMode> {
  return new Map(rects(layout).map((r) => [r.id, paneMode(r, area, r.id === focus)]));
}
