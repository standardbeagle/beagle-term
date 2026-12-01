import { describe, it, expect } from 'vitest';
import { parseChart, layoutChart, niceTicks, MAX_POINTS } from './surface-chart';

describe('parseChart', () => {
  it('reads [x,y] and {x,y} points and drops non-finite ones', () => {
    const c = parseChart({ series: [{ name: 'a', points: [[0, 1], { x: 1, y: 2 }, [2, 'nope'], [3, Infinity]] }] });
    expect(c?.series[0].points).toEqual([[0, 1], [1, 2]]);
    expect(c?.type).toBe('line');
  });

  it('treats string x values as categories, in first-seen order', () => {
    const c = parseChart({ type: 'bar', series: [{ name: 'a', points: [['mon', 1], ['tue', 2]] }, { name: 'b', points: [['tue', 3]] }] });
    expect(c?.categories).toEqual(['mon', 'tue']);
    expect(c?.series[1].points).toEqual([[1, 3]]);
  });

  it('says there is nothing to draw rather than drawing an empty frame', () => {
    expect(parseChart({})).toBeNull();
    expect(parseChart({ series: [{ points: [] }, 'x', null] })).toBeNull();
  });

  it('caps the points it reads', () => {
    const points = Array.from({ length: MAX_POINTS + 50 }, (_, i) => [i, i]);
    expect(parseChart({ series: [{ points }] })?.series[0].points).toHaveLength(MAX_POINTS);
  });
});

describe('layoutChart', () => {
  it('draws a line inside the plot', () => {
    const l = layoutChart(parseChart({ series: [{ name: 'a', points: [[0, 0], [10, 5]] }] })!);
    expect(l.series[0].path.startsWith('M')).toBe(true);
    const nums = l.series[0].path.match(/-?\d+(\.\d+)?/g)!.map(Number);
    for (let i = 0; i < nums.length; i += 2) {
      expect(nums[i]).toBeGreaterThanOrEqual(l.plot.left);
      expect(nums[i]).toBeLessThanOrEqual(l.plot.right);
      expect(nums[i + 1]).toBeGreaterThanOrEqual(l.plot.top);
      expect(nums[i + 1]).toBeLessThanOrEqual(l.plot.bottom);
    }
  });

  it('grows bars from zero, negative ones downward', () => {
    const l = layoutChart(parseChart({ type: 'bar', series: [{ name: 'a', points: [['a', 4], ['b', -2]] }] })!);
    const [up, down] = l.series[0].bars;
    expect(up.y + up.h).toBeCloseTo(down.y, 5);
    expect(up.h).toBeGreaterThan(down.h);
  });

  it('closes an area to the baseline', () => {
    const l = layoutChart(parseChart({ type: 'area', series: [{ name: 'a', points: [[0, 1], [1, 3]] }] })!);
    expect(l.series[0].area?.endsWith('Z')).toBe(true);
  });

  it('says where each point is drawn: on the line, or at the top centre of its bar', () => {
    const line = layoutChart(parseChart({ series: [{ name: 'a', points: [['x', 1], ['y', 3]] }] })!);
    expect(line.series[0].points.map((p) => p.at)).toEqual([0, 1]);
    expect(line.series[0].path).toContain(`M${line.series[0].points[0].x.toFixed(1)},${line.series[0].points[0].y.toFixed(1)}`);
    const bar = layoutChart(parseChart({ type: 'bar', series: [{ name: 'a', points: [['x', 4]] }] })!);
    const [b] = bar.series[0].bars;
    expect(bar.series[0].points[0].x).toBeCloseTo(b.x + b.w / 2, 5);
    expect(bar.series[0].points[0].y).toBeCloseTo(b.y, 5);
  });

  it('copes with a single point', () => {
    const l = layoutChart(parseChart({ series: [{ name: 'a', points: [[5, 5]] }] })!);
    expect(l.series[0].path).toMatch(/^M\d/);
    expect(l.yTicks.length).toBeGreaterThan(0);
  });
});

describe('niceTicks', () => {
  it('rounds to 1-2-5 steps', () => {
    expect(niceTicks(0, 100)).toEqual([0, 20, 40, 60, 80, 100]);
    expect(niceTicks(0, 0.9)).toContain(0.2);
  });
});
