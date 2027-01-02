/**
 * Where each task stands in the picture, left to right: one column for each step of waiting, one band for each group, and the lines between. Pure.
 *
 * A task keeps its place: its column and who it stands beside are settled when it is first seen (`place`), so a result that arrives, a task that
 * ends or finished ones that are unfolded move nothing. Only a new task, another grouping or another width lays out anew.
 */
import type { TaskGroup, TaskLink, TaskNode } from './task-graph';

export interface Placement {
  column: ReadonlyMap<string, number>;
  /** The task it stands beside: the first it waited for. */
  beside: ReadonlyMap<string, string>;
  /** Others waited for it, so it stands at the right of its column, next to them. */
  leads: ReadonlySet<string>;
  /** What is drawn as a box: everything unfinished, and what finished while the picture was open. */
  open: ReadonlySet<string>;
}

export function place(prior: Placement | null, tasks: TaskNode[], links: TaskLink[]): Placement {
  const open = new Set(tasks.filter((t) => t.state !== 'finished' || prior?.open.has(t.key)).map((t) => t.key));
  const waits = new Map<string, string[]>();
  for (const l of links) if (l.open && open.has(l.from) && open.has(l.to)) waits.set(l.to, [...(waits.get(l.to) ?? []), l.from]);
  const column = new Map<string, number>();
  const beside = new Map<string, string>();
  const leads = new Set<string>();
  for (const key of open) {
    const known = prior?.column.get(key);
    if (known === undefined) continue;
    column.set(key, known);
    const at = prior!.beside.get(key);
    if (at !== undefined && open.has(at)) beside.set(key, at);
    if (prior!.leads.has(key)) leads.add(key);
  }
  const under = new Set<string>();
  /** Two plans can name each other: the one met again counts as no step. */
  function columnOf(key: string): number {
    const known = column.get(key);
    if (known !== undefined) return known;
    if (under.has(key)) return -1;
    under.add(key);
    const own = waits.get(key) ?? [];
    const at = own.reduce((most, from) => Math.max(most, columnOf(from) + 1), 0);
    under.delete(key);
    column.set(key, at);
    if (own.length > 0) beside.set(key, own[0]);
    for (const from of own) if (!prior?.column.has(from)) leads.add(from);
    return at;
  }
  for (const key of open) columnOf(key);
  return { column, beside, leads, open };
}

export interface Box { width: number; height: number }
export interface Spot { x: number; y: number; column: number; /** Its place among those side by side in the column. */ side: number; isLast: boolean }
export interface Band { group: TaskGroup; y: number; height: number; /** Finished tasks that are shown, as one line each. */ finished: Array<{ task: TaskNode; x: number; y: number; width: number }> }
export interface Layout {
  spots: Map<string, Spot>;
  bands: Band[];
  /** The size it was laid out at: an index into SIZES, kept while the room stays the same. */
  size: number;
  nodeWidth: number; nodeHeight: number; rowGap: number;
  /** How many lines of text a box has room for besides its title. */
  rich: number;
  columnX: number[]; columnWidth: number[];
  width: number; height: number;
}

/** From few tasks to many: the height of a box, the gap under it, its least width, and how much it says. */
const SIZES = [
  { height: 98, gap: 26, width: 310, rich: 3 }, { height: 86, gap: 26, width: 270, rich: 2 }, { height: 66, gap: 20, width: 230, rich: 1 }, { height: 44, gap: 13, width: 196, rich: 0 }
] as const;
const GUTTER = 46;
const SIDE_GAP = 26;
const LABEL = 136;
const EDGE = 16;
const LINE = 17;
const FINISHED_WIDTH = 290;

export interface LayoutOptions {
  /** Finished tasks that are unfolded, by group. */
  finishedOf: (g: TaskGroup) => TaskNode[];
  /** The lines of text at the left of a group's band; 0: the groups have no names. */
  labelLines: (g: TaskGroup) => number;
  /** The height of a row of finished tasks: more where they are touched. */
  finishedRow?: number;
  /** The size of the last layout in the same room. */
  size?: number;
}

/** The largest boxes that let the unfinished tasks fit the room, else the smallest. */
export function layoutTasks(groups: TaskGroup[], p: Placement, room: Box, o: LayoutOptions): Layout {
  if (o.size !== undefined) return layAt(o.size, groups, p, room, o);
  const size = SIZES.findIndex((_, i) => {
    const l = layAt(i, groups, p, room, { ...o, finishedOf: () => [] });
    return l.height <= room.height && l.width <= room.width + 1;
  });
  return layAt(size < 0 ? SIZES.length - 1 : size, groups, p, room, o);
}

function layAt(size: number, groups: TaskGroup[], p: Placement, room: Box, o: LayoutOptions): Layout {
  const finishedRow = o.finishedRow ?? 25;
  const { height: nodeHeight, gap: rowGap, width: least, rich } = SIZES[size];
  const named = groups.some((g) => o.labelLines(g) > 0);
  const left = named ? LABEL : EDGE;
  const top = Math.max(11, rowGap / 2 + 7);
  const row = nodeHeight + rowGap;
  const columnOf = (t: TaskNode) => p.column.get(t.key) ?? 0;
  const columns = Math.max(1, ...groups.flatMap((g) => g.open.map((t) => columnOf(t) + 1)));

  // A long column gets boxes side by side, as long as they stay readable.
  const beside = Array<number>(columns).fill(1);
  const leads = (t: TaskNode) => p.leads.has(t.key) && columnOf(t) < columns - 1;
  // Those that others wait for all stand at the right edge: boxes beside them would only leave a gap.
  const most = Array.from({ length: columns }, (_, c) => (groups.every((g) => g.open.every((t) => columnOf(t) !== c || leads(t))) ? 0
    : Math.max(0, ...groups.map((g) => g.open.filter((t) => columnOf(t) === c).length))));
  const widthNow = () => {
    const all = beside.reduce((a, b) => a + b, 0);
    return (room.width - left - 14 - (columns - 1) * GUTTER - (all - columns) * SIDE_GAP) / all;
  };
  for (;;) {
    let longest = -1;
    for (let c = 0; c < columns; c++) if (most[c] / beside[c] > 1 && (longest < 0 || most[c] / beside[c] > most[longest] / beside[longest])) longest = c;
    if (longest < 0) break;
    beside[longest]++;
    if (widthNow() < least) { beside[longest]--; break; }
  }
  const nodeWidth = Math.max(178, Math.min(400, widthNow()));
  const columnWidth = beside.map((n) => n * nodeWidth + (n - 1) * SIDE_GAP);
  const columnX: number[] = [];
  let x = left;
  for (const w of columnWidth) { columnX.push(x); x += w + GUTTER; }

  const spots = new Map<string, Spot>();
  const bands: Band[] = [];
  let y = 0;
  for (const group of groups) {
    let rows = 0;
    const rowBeside = (t: TaskNode) => {
      const at = spots.get(p.beside.get(t.key) ?? '');
      return at && at.y >= y ? Math.max(0, Math.round((at.y - y - top) / row)) : 0;
    };
    for (let c = 0; c < columns; c++) {
      const here = group.open.filter((t) => columnOf(t) === c);
      const taken = new Set<string>();
      const put = (t: TaskNode, r: number, side: number) => {
        spots.set(t.key, { x: columnX[c] + side * (nodeWidth + SIDE_GAP), y: y + top + r * row, column: c, side, isLast: side === beside[c] - 1 });
        taken.add(`${r}:${side}`);
        rows = Math.max(rows, r + 1);
      };
      for (const t of here.filter(leads)) {
        let r = rowBeside(t);
        while (taken.has(`${r}:${beside[c] - 1}`)) r++;
        put(t, r, beside[c] - 1);
      }
      for (const t of here.filter((t) => !leads(t)).map((t, i) => ({ t, i, at: rowBeside(t) })).sort((a, b) => a.at - b.at || a.i - b.i).map((s) => s.t)) {
        let r = rowBeside(t);
        let side = 0;
        while (taken.has(`${r}:${side}`)) if (++side >= beside[c]) { side = 0; r++; }
        put(t, r, side);
      }
    }
    let height = top + rows * row;
    const shown = o.finishedOf(group);
    const across = Math.max(1, Math.floor((room.width - left - 14) / FINISHED_WIDTH));
    const each = (room.width - left - 14) / across;
    const finished = shown.map((task, i) => ({ task, x: left + (i % across) * each, y: y + height + Math.floor(i / across) * finishedRow, width: each - 10 }));
    if (shown.length > 0) height += Math.ceil(shown.length / across) * finishedRow + 6;
    height = Math.max(height, o.labelLines(group) * LINE + 20);
    bands.push({ group, y, height, finished });
    y += height;
  }
  return { spots, bands, size, nodeWidth, nodeHeight, rowGap, rich, columnX, columnWidth, width: Math.max(room.width, x - GUTTER + 14), height: y };
}

/** The line from one box to another as an SVG path: along the gaps between boxes, never through one. `lane` keeps the lines of different tasks apart. */
export function linePath(a: Spot, b: Spot, l: Layout, lane: number): string {
  const half = l.nodeHeight / 2;
  const [x0, y0, x1, y1] = [a.x + l.nodeWidth, a.y + half, b.x - 2, b.y + half];
  const off = ((lane % 3) - 1) * 4;
  const turn = l.columnX[a.column] + l.columnWidth[a.column] + 10 + (lane % 5) * 6;
  const points: Array<[number, number]> = [[x0, y0]];
  if (a.isLast) points.push([turn, y0]);
  else {
    const gap = a.y + l.nodeHeight + l.rowGap / 2 + off;
    points.push([x0 + 9, y0], [x0 + 9, gap], [turn, gap]);
  }
  if (b.side === 0 && b.column === a.column + 1) points.push([turn, y1], [x1, y1]);
  else {
    const gap = b.y - l.rowGap / 2 + off;
    points.push([turn, gap], [x1 - 9, gap], [x1 - 9, y1], [x1, y1]);
  }
  return rounded(points);
}

function rounded(p: Array<[number, number]>): string {
  const toward = (from: [number, number], to: [number, number], by: number) => {
    const length = Math.hypot(to[0] - from[0], to[1] - from[1]) || 1;
    return [from[0] + ((to[0] - from[0]) / length) * by, from[1] + ((to[1] - from[1]) / length) * by].map((n) => Math.round(n * 10) / 10).join(',');
  };
  let d = `M${p[0].join(',')}`;
  for (let i = 1; i < p.length - 1; i++) {
    const [before, at, after] = [p[i - 1], p[i], p[i + 1]];
    const r = Math.min(6, Math.hypot(at[0] - before[0], at[1] - before[1]) / 2, Math.hypot(after[0] - at[0], after[1] - at[1]) / 2);
    if (r > 0) d += `L${toward(at, before, r)}Q${at.join(',')} ${toward(at, after, r)}`;
  }
  return `${d}L${p[p.length - 1].join(',')}`;
}

/** The box an arrow key goes to from `key`: the nearest that way, one in line before one off to the side. */
export function boxToward(spots: ReadonlyMap<string, Spot>, key: string, arrow: string): string | null {
  const from = spots.get(key);
  const way = ({ ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] } as Record<string, [number, number]>)[arrow];
  if (!from || !way) return null;
  let best: string | null = null;
  let least = Infinity;
  for (const [other, s] of spots) {
    const [dx, dy] = [s.x - from.x, s.y - from.y];
    const ahead = dx * way[0] + dy * way[1];
    const cost = ahead + 2.5 * (Math.abs(dx * way[1]) + Math.abs(dy * way[0]));
    if (other !== key && ahead >= 8 && cost < least) [best, least] = [other, cost];
  }
  return best;
}
