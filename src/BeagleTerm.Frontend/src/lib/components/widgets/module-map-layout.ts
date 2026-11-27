/**
 * Layout for the Module Map: a layered (Sugiyama-style) drawing of the module dependency graph,
 * hand-rolled because a graph library would be the heaviest thing on the page for a few dozen
 * nodes. Pure and deterministic — same graph, same picture — so it is unit-tested and the widget
 * only draws what this returns.
 *
 *  1. Filter edges to the kinds shown; keep the largest `maxNodes` modules (by the size metric).
 *  2. Break cycles: a DFS in a stable order marks back edges, which are drawn but do not layer.
 *  3. Layer by longest path from the modules nothing depends on, so an importer sits ABOVE what it
 *     imports. Modules with no edges at all go on their own last row instead of crowding row 0.
 *  4. Order each row by the barycentre of its neighbours, a few sweeps down and up.
 *  5. Size each node by sqrt(metric), place rows centred, and route edges as cubic curves.
 */
import type { CodeEdgeKind, CodeModuleEdge, CodeModuleNode } from '$lib/stores/code-intel.svelte';

export type SizeMetric = 'loc' | 'symbols';

export interface ModuleLayoutOptions {
  kinds?: readonly CodeEdgeKind[];
  sizeBy?: SizeMetric;
  maxNodes?: number;
  minRadius?: number;
  maxRadius?: number;
  rowGap?: number;
  nodeGap?: number;
  margin?: number;
  sweeps?: number;
}

export interface PlacedModule {
  id: string;
  node: CodeModuleNode;
  x: number;
  y: number;
  r: number;
  layer: number;
  /** True for a module with no edge of the shown kinds. */
  isolated: boolean;
}

export interface PlacedEdge {
  from: string;
  to: string;
  kind: CodeEdgeKind;
  weight: number;
  /** Drawn against the layering (part of a cycle). */
  back: boolean;
  d: string;
}

export interface ModuleLayout {
  modules: PlacedModule[];
  edges: PlacedEdge[];
  width: number;
  height: number;
  /** Modules left out by `maxNodes`, so the widget can say so. */
  omitted: number;
}

const DEFAULTS: Required<Omit<ModuleLayoutOptions, 'kinds'>> = {
  sizeBy: 'loc',
  maxNodes: 150,
  minRadius: 8,
  maxRadius: 30,
  rowGap: 110,
  nodeGap: 28,
  margin: 40,
  sweeps: 4
};

const metric = (n: CodeModuleNode, by: SizeMetric) => Math.max(0, by === 'loc' ? n.loc : n.symbols);

export function radiusFor(value: number, max: number, minR: number, maxR: number): number {
  if (max <= 0) return minR;
  return minR + (maxR - minR) * Math.sqrt(Math.max(0, value) / max);
}

export function layoutModuleMap(
  nodes: readonly CodeModuleNode[],
  edges: readonly CodeModuleEdge[],
  options: ModuleLayoutOptions = {}
): ModuleLayout {
  const o = { ...DEFAULTS, ...options };
  const kinds = new Set<CodeEdgeKind>(options.kinds ?? ['import', 'call']);

  // 1. Keep the largest modules; ties by id so the cut is stable.
  const ranked = [...nodes].sort((a, b) => metric(b, o.sizeBy) - metric(a, o.sizeBy) || a.id.localeCompare(b.id));
  const kept = ranked.slice(0, Math.max(0, o.maxNodes));
  const omitted = nodes.length - kept.length;
  const byId = new Map(kept.map((n) => [n.id, n]));
  const ids = [...byId.keys()].sort();

  // Merge parallel edges of one kind: their weights add.
  const merged = new Map<string, { from: string; to: string; kind: CodeEdgeKind; weight: number }>();
  for (const e of edges) {
    if (!kinds.has(e.kind) || !byId.has(e.from) || !byId.has(e.to) || e.from === e.to) continue;
    const key = `${e.from}\u0000${e.to}\u0000${e.kind}`;
    const m = merged.get(key);
    if (m) m.weight += e.weight;
    else merged.set(key, { from: e.from, to: e.to, kind: e.kind, weight: e.weight });
  }
  const shown = [...merged.values()].sort((a, b) =>
    a.from.localeCompare(b.from) || a.to.localeCompare(b.to) || a.kind.localeCompare(b.kind));

  const out = new Map<string, string[]>(ids.map((id) => [id, []]));
  const inn = new Map<string, string[]>(ids.map((id) => [id, []]));
  for (const e of shown) {
    if (!out.get(e.from)!.includes(e.to)) out.get(e.from)!.push(e.to);
    if (!inn.get(e.to)!.includes(e.from)) inn.get(e.to)!.push(e.from);
  }
  for (const list of out.values()) list.sort();

  // 2. Back edges by iterative DFS, sources first so a cycle breaks at its deepest point.
  const back = new Set<string>();
  const state = new Map<string, 0 | 1 | 2>();
  const starts = [...ids].sort((a, b) => (inn.get(a)!.length - inn.get(b)!.length) || a.localeCompare(b));
  for (const start of starts) {
    if (state.get(start)) continue;
    const stack: Array<{ id: string; i: number }> = [{ id: start, i: 0 }];
    state.set(start, 1);
    while (stack.length) {
      const top = stack[stack.length - 1];
      const next = out.get(top.id)![top.i++];
      if (next === undefined) { state.set(top.id, 2); stack.pop(); continue; }
      const s = state.get(next) ?? 0;
      if (s === 1) back.add(`${top.id}\u0000${next}`);
      else if (s === 0) { state.set(next, 1); stack.push({ id: next, i: 0 }); }
    }
  }
  const isBack = (from: string, to: string) => back.has(`${from}\u0000${to}`);

  // 3. Longest-path layering over the acyclic part (Kahn).
  const isolated = new Set(ids.filter((id) => out.get(id)!.length === 0 && inn.get(id)!.length === 0));
  const layer = new Map<string, number>();
  const indeg = new Map<string, number>();
  for (const id of ids) indeg.set(id, inn.get(id)!.filter((f) => !isBack(f, id)).length);
  const queue = ids.filter((id) => !isolated.has(id) && indeg.get(id) === 0);
  for (const id of queue) layer.set(id, 0);
  for (let qi = 0; qi < queue.length; qi++) {
    const id = queue[qi];
    for (const to of out.get(id)!) {
      if (isBack(id, to)) continue;
      layer.set(to, Math.max(layer.get(to) ?? 0, layer.get(id)! + 1));
      const d = indeg.get(to)! - 1;
      indeg.set(to, d);
      if (d === 0) queue.push(to);
    }
  }
  const connectedLayers = Math.max(-1, ...[...layer.values()]) + 1;
  for (const id of isolated) layer.set(id, connectedLayers);

  const rows: string[][] = [];
  for (const id of ids) {
    const l = layer.get(id) ?? 0;
    (rows[l] ??= []).push(id);
  }
  for (let i = 0; i < rows.length; i++) rows[i] ??= [];

  // 4. Barycentre ordering. Positions are indices within a row; isolated row is left sorted.
  const pos = new Map<string, number>();
  const reindex = (row: string[]) => row.forEach((id, i) => pos.set(id, i));
  rows.forEach(reindex);
  const neighbours = (id: string, dir: 'up' | 'down') => (dir === 'up' ? inn.get(id)! : out.get(id)!)
    .filter((n) => !isolated.has(n));
  const sortRow = (row: string[], dir: 'up' | 'down') => {
    const bary = new Map<string, number>();
    for (const id of row) {
      const ns = neighbours(id, dir);
      bary.set(id, ns.length ? ns.reduce((s, n) => s + pos.get(n)!, 0) / ns.length : pos.get(id)!);
    }
    row.sort((a, b) => bary.get(a)! - bary.get(b)! || a.localeCompare(b));
    reindex(row);
  };
  for (let s = 0; s < o.sweeps; s++) {
    for (let l = 1; l < connectedLayers; l++) sortRow(rows[l], 'up');
    for (let l = connectedLayers - 2; l >= 0; l--) sortRow(rows[l], 'down');
  }

  // 5. Geometry.
  const maxMetric = Math.max(0, ...kept.map((n) => metric(n, o.sizeBy)));
  const radius = new Map(ids.map((id) => [id, radiusFor(metric(byId.get(id)!, o.sizeBy), maxMetric, o.minRadius, o.maxRadius)]));
  const rowWidth = (row: string[]) =>
    row.reduce((w, id) => w + 2 * radius.get(id)!, 0) + Math.max(0, row.length - 1) * o.nodeGap;
  const widest = Math.max(0, ...rows.map(rowWidth));
  const width = widest + 2 * o.margin;
  const placed = new Map<string, PlacedModule>();
  rows.forEach((row, l) => {
    let x = o.margin + (widest - rowWidth(row)) / 2;
    for (const id of row) {
      const r = radius.get(id)!;
      placed.set(id, {
        id, node: byId.get(id)!, x: x + r, y: o.margin + o.maxRadius + l * o.rowGap, r, layer: l,
        isolated: isolated.has(id)
      });
      x += 2 * r + o.nodeGap;
    }
  });
  const height = rows.length === 0 ? 0 : o.margin * 2 + o.maxRadius * 2 + (rows.length - 1) * o.rowGap;

  const placedEdges: PlacedEdge[] = shown.map((e) => {
    const a = placed.get(e.from)!;
    const b = placed.get(e.to)!;
    const backEdge = isBack(e.from, e.to) || b.layer <= a.layer;
    let d: string;
    if (!backEdge) {
      const y1 = a.y + a.r;
      const y2 = b.y - b.r;
      const my = (y1 + y2) / 2;
      d = `M${f(a.x)},${f(y1)} C${f(a.x)},${f(my)} ${f(b.x)},${f(my)} ${f(b.x)},${f(y2)}`;
    } else {
      // Against the flow, or within a row: bow out to the side so it never hides under a forward edge.
      const bow = Math.max(40, Math.abs(a.y - b.y) / 2);
      const side = a.x <= b.x ? -1 : 1;
      d = `M${f(a.x + side * a.r)},${f(a.y)} C${f(a.x + side * bow)},${f(a.y)} ${f(b.x + side * bow)},${f(b.y)} ${f(b.x + side * b.r)},${f(b.y)}`;
    }
    return { ...e, back: backEdge, d };
  });

  return { modules: [...placed.values()], edges: placedEdges, width, height, omitted };
}

const f = (n: number) => (Math.round(n * 10) / 10).toString();

/** The modules within `hops` edges of `id` (either direction), for hover/selection highlighting. */
export function neighbourhood(edges: readonly { from: string; to: string }[], id: string): Set<string> {
  const near = new Set([id]);
  for (const e of edges) {
    if (e.from === id) near.add(e.to);
    if (e.to === id) near.add(e.from);
  }
  return near;
}

/** Zoom about a point: the new view transform for a wheel delta. Clamped to [min, max]. */
export function zoomAt(
  view: { x: number; y: number; k: number },
  px: number,
  py: number,
  factor: number,
  min = 0.2,
  max = 4
): { x: number; y: number; k: number } {
  const k = Math.min(max, Math.max(min, view.k * factor));
  const ratio = k / view.k;
  return { k, x: px - (px - view.x) * ratio, y: py - (py - view.y) * ratio };
}

/** The transform that fits a `w`×`h` drawing into a `vw`×`vh` viewport, never enlarging past 1. */
export function fitView(w: number, h: number, vw: number, vh: number): { x: number; y: number; k: number } {
  if (w <= 0 || h <= 0 || vw <= 0 || vh <= 0) return { x: 0, y: 0, k: 1 };
  const k = Math.min(1, vw / w, vh / h);
  return { k, x: (vw - w * k) / 2, y: (vh - h * k) / 2 };
}
