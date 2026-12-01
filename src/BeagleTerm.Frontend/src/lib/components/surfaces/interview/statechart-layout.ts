/**
 * A statechart question's picture: states in layers, top to bottom, arrows between them. Pure and
 * small on purpose (beaglectl caps a chart at 16 states and 20 arrows), so no graph-layout library:
 *
 *  - layers by breadth-first search from the initial states (else the states nothing points to, else
 *    the first), restarting from any state not reached;
 *  - one barycenter pass orders each layer by where its predecessors sit;
 *  - a forward arrow is a curve from the bottom of one box to the top of the next; an arrow back up or
 *    within a layer bows out to the right; an arrow to itself is a loop.
 */
import type { ChartArrow, ChartState } from './interview-model';

export interface LaidState extends ChartState {
  x: number;
  y: number;
  w: number;
  h: number;
  layer: number;
}

export interface LaidArrow extends ChartArrow {
  path: string;
  labelX: number;
  labelY: number;
  back: boolean;
}

export interface StatechartLayout {
  width: number;
  height: number;
  states: LaidState[];
  arrows: LaidArrow[];
}

const BOX_H = 32;
const LAYER_GAP = 64;
const GAP_X = 28;
const PAD = 16;

export const boxWidth = (label: string) => Math.max(70, Math.min(160, label.length * 7 + 20));

export function layoutStatechart(states: readonly ChartState[], arrows: readonly ChartArrow[]): StatechartLayout {
  const ids = states.map((s) => s.id);
  const out = new Map<string, string[]>(ids.map((id) => [id, []]));
  const indegree = new Map<string, number>(ids.map((id) => [id, 0]));
  for (const a of arrows) {
    if (a.from === a.to || !out.has(a.from) || !out.has(a.to)) continue;
    out.get(a.from)!.push(a.to);
    indegree.set(a.to, indegree.get(a.to)! + 1);
  }

  // Layers: BFS from the roots, then from whatever is left.
  const layer = new Map<string, number>();
  const bfs = (roots: string[]) => {
    const queue = roots.filter((r) => !layer.has(r));
    for (const r of queue) layer.set(r, 0);
    while (queue.length) {
      const id = queue.shift()!;
      for (const to of out.get(id)!) {
        if (layer.has(to)) continue;
        layer.set(to, layer.get(id)! + 1);
        queue.push(to);
      }
    }
  };
  const initial = states.filter((s) => s.initial).map((s) => s.id);
  const sources = ids.filter((id) => indegree.get(id) === 0);
  bfs(initial.length ? initial : sources.length ? sources : ids.slice(0, 1));
  for (const id of ids) if (!layer.has(id)) bfs([id]);

  const layers: string[][] = [];
  for (const id of ids) (layers[layer.get(id)!] ??= []).push(id);

  // One barycenter pass: each layer ordered by the mean position of its predecessors above.
  const pos = new Map<string, number>();
  layers[0]?.forEach((id, i) => pos.set(id, i));
  for (let l = 1; l < layers.length; l++) {
    const bary = (id: string) => {
      const preds = arrows.filter((a) => a.to === id && a.from !== id && (layer.get(a.from) ?? l) < l).map((a) => pos.get(a.from) ?? 0);
      return preds.length ? preds.reduce((x, y) => x + y, 0) / preds.length : Number.MAX_SAFE_INTEGER;
    };
    const order = layers[l].map((id, i) => ({ id, i, b: bary(id) })).sort((a, b) => a.b - b.b || a.i - b.i);
    layers[l] = order.map((o) => o.id);
    layers[l].forEach((id, i) => pos.set(id, i));
  }

  const byId = new Map(states.map((s) => [s.id, s]));
  const rowWidth = (row: string[]) => row.reduce((w, id) => w + boxWidth(byId.get(id)!.label), 0) + GAP_X * (row.length - 1);
  const width = Math.max(...layers.map(rowWidth), 120) + PAD * 2 + 60; // room on the right for arrows that bow out
  const laid = new Map<string, LaidState>();
  layers.forEach((row, l) => {
    let x = PAD + (width - 60 - PAD * 2 - rowWidth(row)) / 2;
    for (const id of row) {
      const s = byId.get(id)!;
      const w = boxWidth(s.label);
      laid.set(id, { ...s, x, y: PAD + l * (BOX_H + LAYER_GAP), w, h: BOX_H, layer: l });
      x += w + GAP_X;
    }
  });
  const height = PAD * 2 + layers.length * BOX_H + (layers.length - 1) * LAYER_GAP;

  // Arrows; a second arrow between the same pair bows a little further.
  const seen = new Map<string, number>();
  const f = (n: number) => n.toFixed(1);
  const laidArrows = arrows.flatMap((a): LaidArrow[] => {
    const s = laid.get(a.from);
    const t = laid.get(a.to);
    if (!s || !t) return [];
    const pair = [a.from, a.to].sort().join('\u0000');
    const k = seen.get(pair) ?? 0;
    seen.set(pair, k + 1);
    if (a.from === a.to) {
      const x = s.x + s.w;
      const y = s.y + s.h / 2;
      const r = 14 + k * 6;
      return [{ ...a, back: false, path: `M${f(x)},${f(y - 6)}C${f(x + r * 2)},${f(y - r * 2)} ${f(x + r * 2)},${f(y + r * 2)} ${f(x)},${f(y + 6)}`,
        labelX: x + r * 1.6, labelY: y }];
    }
    if (t.layer > s.layer) {
      const x1 = s.x + s.w / 2 + k * 8;
      const y1 = s.y + s.h;
      const x2 = t.x + t.w / 2 + k * 8;
      const y2 = t.y;
      const dy = (y2 - y1) / 2;
      return [{ ...a, back: false, path: `M${f(x1)},${f(y1)}C${f(x1)},${f(y1 + dy)} ${f(x2)},${f(y2 - dy)} ${f(x2)},${f(y2)}`,
        labelX: (x1 + x2) / 2, labelY: (y1 + y2) / 2 }];
    }
    // Back up, or across one layer: out of the right side of one, into the right side of the other.
    const x1 = s.x + s.w;
    const y1 = s.y + s.h / 2 + (t.layer === s.layer ? 0 : -6);
    const x2 = t.x + t.w;
    const y2 = t.y + t.h / 2 + (t.layer === s.layer ? 0 : 6);
    const bow = Math.max(x1, x2) + 30 + k * 14;
    return [{ ...a, back: true, path: `M${f(x1)},${f(y1)}C${f(bow)},${f(y1)} ${f(bow)},${f(y2)} ${f(x2)},${f(y2)}`,
      labelX: bow - 8, labelY: (y1 + y2) / 2 }];
  });

  return { width, height, states: [...laid.values()], arrows: laidArrows };
}
