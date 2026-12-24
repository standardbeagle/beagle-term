/**
 * The geometry of a `chart` (a surface, a published widget, or a notice's ```chart block): line,
 * area, bar or scatter series laid out in a fixed viewBox with nice-rounded axis ticks, or one
 * series as a pie. Pure, so it is tested without a DOM and costs
 * the startup bundle nothing; SurfaceChart.svelte draws what this returns.
 *
 * Input is untrusted program output: non-finite points are dropped, series and points are capped,
 * and a chart with nothing drawable says so rather than drawing an empty frame.
 */

import { upTo } from '$lib/utils/formats.svelte';

export type ChartType = 'line' | 'area' | 'bar' | 'scatter' | 'pie';

const CHART_TYPES: readonly ChartType[] = ['line', 'area', 'bar', 'scatter', 'pie'];

export interface ChartSeries {
  name: string;
  points: Array<[number, number]>;
}

export interface ChartInput {
  type: ChartType;
  xLabel?: string;
  yLabel?: string;
  series: ChartSeries[];
  /** x values were strings: categories, drawn in order. */
  categories: string[] | null;
}

export interface ChartTick {
  value: number;
  pos: number;
  label: string;
}

export interface ChartLayout {
  width: number;
  height: number;
  plot: { left: number; top: number; right: number; bottom: number };
  xTicks: ChartTick[];
  yTicks: ChartTick[];
  series: Array<{
    name: string; index: number; path: string; area: string | null; bars: Array<{ x: number; y: number; w: number; h: number; value: number }>;
    /** Where each point is drawn (a bar's top centre): what a click on the chart is matched against. */
    points: Array<{ x: number; y: number; at: number; value: number }>;
  }>;
}

export const MAX_SERIES = 12;
export const MAX_POINTS = 2000;

/** Reads a surface's `data` into a chart, or null when nothing in it can be drawn. */
export function parseChart(data: Record<string, unknown>): ChartInput | null {
  const type: ChartType = CHART_TYPES.includes(data.type as ChartType) ? (data.type as ChartType) : 'line';
  const rawSeries = Array.isArray(data.series) ? data.series.slice(0, MAX_SERIES) : [];
  const categories: string[] = [];
  const categoryIndex = new Map<string, number>();
  let usesCategories = false;
  const series: ChartSeries[] = [];
  for (const [i, raw] of rawSeries.entries()) {
    if (!raw || typeof raw !== 'object') continue;
    const s = raw as { name?: unknown; points?: unknown };
    const points: Array<[number, number]> = [];
    for (const p of Array.isArray(s.points) ? s.points.slice(0, MAX_POINTS) : []) {
      let x: unknown, y: unknown;
      if (Array.isArray(p)) [x, y] = p;
      else if (p && typeof p === 'object') ({ x, y } = p as { x?: unknown; y?: unknown });
      else continue;
      const yn = Number(y);
      if (!Number.isFinite(yn)) continue;
      if (typeof x === 'string') {
        usesCategories = true;
        if (!categoryIndex.has(x)) {
          categoryIndex.set(x, categories.length);
          categories.push(x);
        }
        points.push([categoryIndex.get(x)!, yn]);
      } else if (Number.isFinite(Number(x))) {
        points.push([Number(x), yn]);
      }
    }
    if (points.length) series.push({ name: typeof s.name === 'string' ? s.name : `series ${i + 1}`, points });
  }
  if (!series.length) return null;
  // A pie is one series of positive parts; a pie with none says so instead of drawing a ring.
  if (type === 'pie' && !series[0].points.some((p) => p[1] > 0)) return null;
  const axis = (k: string) => {
    const a = data[k];
    return a && typeof a === 'object' && typeof (a as { label?: unknown }).label === 'string'
      ? (a as { label: string }).label : undefined;
  };
  return { type, series, xLabel: axis('x'), yLabel: axis('y'), categories: usesCategories ? categories : null };
}

/** Round tick steps (1, 2, 5 × 10ⁿ) covering [min, max] in about `count` steps. */
export function niceTicks(min: number, max: number, count = 5): number[] {
  if (min === max) {
    const pad = Math.abs(min) || 1;
    min -= pad;
    max += pad;
  }
  const raw = (max - min) / count;
  const mag = 10 ** Math.floor(Math.log10(raw));
  const norm = raw / mag;
  const step = (norm < 1.5 ? 1 : norm < 3 ? 2 : norm < 7 ? 5 : 10) * mag;
  const start = Math.floor(min / step) * step;
  const ticks: number[] = [];
  for (let v = start; v <= max + step * 0.5 && ticks.length < 50; v += step) ticks.push(Number(v.toPrecision(12)));
  return ticks;
}

export function formatTick(v: number): string {
  const a = Math.abs(v);
  if (a >= 1e9) return `${upTo(v / 1e9, 1)}G`;
  if (a >= 1e6) return `${upTo(v / 1e6, 1)}M`;
  if (a >= 1e4) return `${upTo(v / 1e3, 1)}k`;
  return upTo(v, 2);
}

export function layoutChart(input: ChartInput, width = 480, height = 200): ChartLayout {
  const plot = { left: 44, top: 8, right: width - 8, bottom: height - (input.xLabel ? 34 : 22) };
  const all = input.series.flatMap((s) => s.points);
  const isBar = input.type === 'bar';
  let yMin = Math.min(...all.map((p) => p[1]));
  let yMax = Math.max(...all.map((p) => p[1]));
  if (isBar || input.type === 'area') {
    yMin = Math.min(0, yMin);
    yMax = Math.max(0, yMax);
  }
  const yt = niceTicks(yMin, yMax);
  yMin = Math.min(yMin, yt[0]);
  yMax = Math.max(yMax, yt[yt.length - 1]);

  const cats = input.categories;
  let xMin: number, xMax: number;
  if (cats || isBar) {
    const n = cats ? cats.length : Math.max(...all.map((p) => p[0])) + 1;
    xMin = -0.5;
    xMax = Math.max(n, 1) - 0.5;
  } else {
    xMin = Math.min(...all.map((p) => p[0]));
    xMax = Math.max(...all.map((p) => p[0]));
    if (xMin === xMax) {
      xMin -= 1;
      xMax += 1;
    }
  }
  const sx = (x: number) => plot.left + ((x - xMin) / (xMax - xMin)) * (plot.right - plot.left);
  const sy = (y: number) => plot.bottom - ((y - yMin) / (yMax - yMin || 1)) * (plot.bottom - plot.top);

  const yTicks = yt.filter((v) => v >= yMin && v <= yMax).map((v) => ({ value: v, pos: sy(v), label: formatTick(v) }));
  let xTicks: ChartTick[];
  if (cats) {
    const every = Math.ceil(cats.length / 8);
    xTicks = cats.flatMap((c, i) => (i % every === 0 ? [{ value: i, pos: sx(i), label: c.length > 12 ? c.slice(0, 11) + '…' : c }] : []));
  } else if (isBar) {
    xTicks = [];
  } else {
    xTicks = niceTicks(xMin, xMax).filter((v) => v >= xMin && v <= xMax).map((v) => ({ value: v, pos: sx(v), label: formatTick(v) }));
  }

  const n = input.series.length;
  const slot = (plot.right - plot.left) / Math.max(1, xMax - xMin);
  const barW = Math.max(1, (slot * 0.8) / n);
  const zero = sy(Math.max(yMin, Math.min(0, yMax)));

  const series = input.series.map((s, index) => {
    const pts = [...s.points].sort((a, b) => a[0] - b[0]);
    const path = isBar || input.type === 'scatter' ? '' : pts.map(([x, y], i) => `${i ? 'L' : 'M'}${sx(x).toFixed(1)},${sy(y).toFixed(1)}`).join('');
    const area = input.type === 'area' && pts.length
      ? `${path}L${sx(pts[pts.length - 1][0]).toFixed(1)},${zero.toFixed(1)}L${sx(pts[0][0]).toFixed(1)},${zero.toFixed(1)}Z`
      : null;
    const bars = isBar
      ? pts.map(([x, y]) => {
          const top = Math.min(sy(y), zero);
          return { x: sx(x) - (slot * 0.8) / 2 + index * barW, y: top, w: barW, h: Math.abs(sy(y) - zero), value: y };
        })
      : [];
    const points = pts.map(([x, y]) => ({ x: isBar ? sx(x) - (slot * 0.8) / 2 + index * barW + barW / 2 : sx(x), y: sy(y), at: x, value: y }));
    return { name: s.name, index, path, area, bars, points };
  });

  return { width, height, plot, xTicks, yTicks, series };
}

export const MAX_SLICES = 24;

export interface PieLayout {
  width: number;
  height: number;
  cx: number;
  cy: number;
  r: number;
  slices: Array<{ label: string; value: number; share: number; index: number; path: string }>;
}

/**
 * A pie of the FIRST series: each point is a part, its x the label (a category, or the number) and
 * its y the size. Parts that are not positive are left out; past MAX_SLICES the rest are one "other".
 */
export function layoutPie(input: ChartInput, width = 480, height = 200): PieLayout {
  const cx = Math.min(width, height) / 2 + 8;
  const cy = height / 2;
  const r = Math.min(width, height) / 2 - 10;
  const label = (x: number) => (input.categories ? input.categories[x] ?? String(x) : formatTick(x));
  let parts = input.series[0].points.filter((p) => p[1] > 0).map(([x, y]) => ({ label: label(x), value: y }));
  if (parts.length > MAX_SLICES) {
    const rest = parts.slice(MAX_SLICES - 1).reduce((sum, p) => sum + p.value, 0);
    parts = [...parts.slice(0, MAX_SLICES - 1), { label: 'other', value: rest }];
  }
  const total = parts.reduce((sum, p) => sum + p.value, 0);
  let angle = -Math.PI / 2;
  const at = (a: number) => `${(cx + r * Math.cos(a)).toFixed(2)},${(cy + r * Math.sin(a)).toFixed(2)}`;
  const slices = parts.map((p, index) => {
    const share = total > 0 ? p.value / total : 0;
    const start = angle;
    const end = angle + share * Math.PI * 2;
    angle = end;
    // A whole circle cannot be one arc (its ends coincide): draw it as two halves.
    const path = share >= 0.9999
      ? `M${at(start)}A${r},${r} 0 1 1 ${at(start + Math.PI)}A${r},${r} 0 1 1 ${at(start)}Z`
      : `M${cx},${cy}L${at(start)}A${r},${r} 0 ${end - start > Math.PI ? 1 : 0} 1 ${at(end)}Z`;
    return { label: p.label, value: p.value, share, index, path };
  });
  return { width, height, cx, cy, r, slices };
}
