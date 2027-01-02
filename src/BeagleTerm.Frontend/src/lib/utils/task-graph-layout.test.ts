import { describe, expect, it } from 'vitest';
import { graphTask, manyTasks, needs, taskGraph } from '$lib/components/plan/graph-fixtures';
import { LOCAL, host } from '$lib/components/plan/plan-fixtures';
import type { TaskGraphResult } from '$lib/types/task-graph';
import { groupTasks, pictureOf, type GroupBy } from './task-graph';
import { boxToward, layoutTasks, linePath, place, type Layout, type Placement } from './task-graph-layout';

const ROOM = { width: 1200, height: 700 };
function draw(g: TaskGraphResult, prior: Placement | null = null, by: GroupBy = 'none', room = ROOM, size?: number): { p: Placement; l: Layout; links: ReturnType<typeof pictureOf>['links'] } {
  const pic = pictureOf([host(g)]);
  const p = place(prior, pic.tasks, pic.links);
  const l = layoutTasks(groupTasks(pic.tasks, by, (t) => p.open.has(t.key)), p, room, { finishedOf: () => [], labelLines: () => (by === 'none' ? 0 : 2), size });
  return { p, l, links: pic.links };
}
const key = (id: string) => `${LOCAL} ${id}`;
const spotsOf = (l: Layout) => Object.fromEntries([...l.spots].map(([k, s]) => [k, [s.x, s.y]]));

function overlaps(l: Layout): number {
  const all = [...l.spots.values()];
  return all.flatMap((a, i) => all.slice(i + 1).filter((b) => Math.abs(a.x - b.x) < l.nodeWidth && Math.abs(a.y - b.y) < l.nodeHeight)).length;
}
/** Every straight piece of a line: [x0, y0, x1, y1]. */
function pieces(path: string): number[][] {
  const at = [...path.matchAll(/(-?[\d.]+),(-?[\d.]+)/g)].map((m) => [Number(m[1]), Number(m[2])]);
  return at.slice(1).map((p, i) => [...at[i], ...p]);
}
function crossedBoxes(l: Layout, links: Array<{ from: string; to: string; open: boolean }>): number {
  return links.filter((k) => k.open).reduce((n, k, lane) => {
    const path = pieces(linePath(l.spots.get(k.from)!, l.spots.get(k.to)!, l, lane));
    return n + [...l.spots].filter(([id, s]) => id !== k.from && id !== k.to
      && path.some(([x0, y0, x1, y1]) => Math.min(x0, x1) < s.x + l.nodeWidth && Math.max(x0, x1) > s.x && Math.min(y0, y1) < s.y + l.nodeHeight && Math.max(y0, y1) > s.y)).length;
  }, 0);
}

describe('where tasks stand', () => {
  it('puts each right of everything it waits for', () => {
    const { l, links } = draw(taskGraph());
    for (const k of links.filter((x) => x.open)) expect(l.spots.get(k.to)!.column, `${k.from} > ${k.to}`).toBeGreaterThan(l.spots.get(k.from)!.column);
    expect(l.spots.get(key('b-load'))!.column).toBe(2);
    expect(l.spots.has(key('b-done'))).toBe(false);
  });

  it('keeps every one in its place when a result arrives, a task ends, and finished ones are shown', () => {
    const first = draw(taskGraph());
    const g = taskGraph();
    g.tasks = g.tasks.map((t) => (t.id === 'b-store' ? { ...t, state: 'finished', endedAt: 1 } : t.id === 'b-passkeys' ? { ...t, state: 'running' } : t));
    g.waits = g.waits.map((w) => (w.from === 'b-store' ? { ...w, open: false } : w));
    const then = draw(g, first.p, 'none', ROOM, first.l.size);
    expect(spotsOf(then.l)).toEqual(spotsOf(first.l));
    // A new picture starts without it.
    expect(draw(g).l.spots.has(key('b-store'))).toBe(false);
  });

  it('leaves no gap at the left where every first task is waited for', () => {
    const g = taskGraph();
    g.tasks = ['a', 'b', 'c', 'd'].flatMap((id) => [graphTask(id, id), graphTask(`${id}2`, id)]);
    g.waits = ['a', 'b', 'c', 'd'].map((id) => needs(id, `${id}2`));
    g.chains = [];
    const { l } = draw(g, null, 'project');
    const first = [...l.spots.values()].filter((s) => s.column === 0);
    expect(first).toHaveLength(4);
    expect(new Set(first.map((s) => s.side))).toEqual(new Set([0]));
  });

  it('adds a new task without moving the columns of the others', () => {
    const first = draw(taskGraph());
    const g = taskGraph();
    g.tasks.push(graphTask('b-new', 'New'));
    g.waits.push(needs('b-load', 'b-new'));
    const then = draw(g, first.p);
    expect(then.p.column.get(key('b-new'))).toBe(3);
    for (const [k, c] of first.p.column) expect(then.p.column.get(k)).toBe(c);
  });

  it('draws plans that name each other', () => {
    const g = taskGraph({ tasks: [graphTask('a', 'A'), graphTask('b', 'B'), graphTask('c', 'C')], waits: [needs('a', 'b'), needs('b', 'a'), needs('c', 'c')], chains: [] });
    const { l } = draw(g);
    expect(l.spots.size).toBe(3);
    expect(overlaps(l)).toBe(0);
  });

  it.each([[60, 'none'], [60, 'project'], [300, 'none'], [300, 'project'], [300, 'state']] as const)('has room for %i tasks, grouped by %s, and no line goes through a box', (n, by) => {
    const began = performance.now();
    const { l, links } = draw(manyTasks(n), null, by);
    expect(l.spots.size).toBe(n);
    expect(overlaps(l)).toBe(0);
    expect(l.nodeWidth).toBeGreaterThanOrEqual(178);
    expect(crossedBoxes(l, links)).toBe(0);
    console.info(`[layout] ${n} by ${by}: ${Math.round(performance.now() - began)} ms, ${Math.round(l.width)} x ${Math.round(l.height)}`);
  });

  it('keeps each group in a band of its own', () => {
    const { l } = draw(manyTasks(60), null, 'project');
    for (const b of l.bands) for (const t of b.group.open) {
      const s = l.spots.get(t.key)!;
      expect(s.y).toBeGreaterThanOrEqual(b.y);
      expect(s.y + l.nodeHeight).toBeLessThanOrEqual(b.y + b.height);
    }
  });

  it('goes by arrow to the nearest box that way', () => {
    const { l } = draw(taskGraph());
    expect(boxToward(l.spots, key('b-store'), 'ArrowRight')).toBe(key('b-passkeys'));
    expect(boxToward(l.spots, key('b-passkeys'), 'ArrowLeft')).toBe(key('b-store'));
    expect(boxToward(l.spots, key('b-store'), 'ArrowLeft')).toBeNull();
    expect(boxToward(l.spots, key('b-store'), 'Enter')).toBeNull();
  });
});
