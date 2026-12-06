import { describe, it, expect } from 'vitest';
import { parseChart, layoutChart, layoutPie, niceTicks, MAX_POINTS, MAX_SLICES } from './surface-chart';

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

describe('pie and scatter', () => {
  it('a pie is the first series as parts; non-positive parts are left out', () => {
    const c = parseChart({ type: 'pie', series: [{ name: 't', points: [['pass', 3], ['fail', 1], ['skip', 0], ['neg', -2]] }] })!;
    expect(c.type).toBe('pie');
    const pie = layoutPie(c);
    expect(pie.slices.map((s) => [s.label, s.share])).toEqual([['pass', 0.75], ['fail', 0.25]]);
    expect(pie.slices[0].path).toMatch(/^M[\d.]+,[\d.]+L/);
  });

  it('a pie of one part is a whole circle, and one with no positive part is nothing', () => {
    const whole = layoutPie(parseChart({ type: 'pie', series: [{ name: 't', points: [['all', 5]] }] })!);
    expect(whole.slices[0].share).toBe(1);
    expect(whole.slices[0].path.match(/A/g)).toHaveLength(2);
    expect(parseChart({ type: 'pie', series: [{ name: 't', points: [['a', 0]] }] })).toBeNull();
  });

  it(`folds parts past ${MAX_SLICES} into "other"`, () => {
    const points = Array.from({ length: MAX_SLICES + 6 }, (_, i) => [`p${i}`, 1]);
    const pie = layoutPie(parseChart({ type: 'pie', series: [{ name: 't', points }] })!);
    expect(pie.slices).toHaveLength(MAX_SLICES);
    expect(pie.slices[MAX_SLICES - 1]).toMatchObject({ label: 'other', value: 7 });
  });

  it('a scatter has points and no line', () => {
    const l = layoutChart(parseChart({ type: 'scatter', series: [{ name: 's', points: [[3, 1], [1, 2]] }] })!);
    expect(l.series[0].path).toBe('');
    expect(l.series[0].points).toHaveLength(2);
  });

  it('an unknown type is drawn as a line', () => {
    expect(parseChart({ type: 'donut', series: [{ name: 's', points: [[0, 1]] }] })!.type).toBe('line');
  });
});
