import { describe, it, expect } from 'vitest';
import { boxWidth, layoutStatechart } from './statechart-layout';

const st = (id: string, extra: Record<string, unknown> = {}) => ({ id, label: id.toUpperCase(), ...extra });

describe('layoutStatechart', () => {
  it('layers from the initial state, and an arrow back up bows out to the side', () => {
    const l = layoutStatechart(
      [st('done'), st('queued', { initial: true }), st('running')],
      [{ id: 'a1', from: 'queued', to: 'running' }, { id: 'a2', from: 'running', to: 'done' }, { id: 'a3', from: 'running', to: 'queued' }]
    );
    const layer = Object.fromEntries(l.states.map((s) => [s.id, s.layer]));
    expect(layer).toEqual({ queued: 0, running: 1, done: 2 });
    const y = Object.fromEntries(l.states.map((s) => [s.id, s.y]));
    expect(y.queued).toBeLessThan(y.running);
    expect(l.arrows.find((a) => a.id === 'a1')!.back).toBe(false);
    expect(l.arrows.find((a) => a.id === 'a3')!.back).toBe(true);
    for (const a of l.arrows) expect(a.path).toMatch(/^M[\d.]+,[\d.]+C/);
    expect(l.height).toBeGreaterThan(3 * 32);
  });

  it('places every state, even one nothing reaches, and draws a self-loop', () => {
    const l = layoutStatechart([st('a'), st('b'), st('lonely')], [{ id: 'x', from: 'a', to: 'b' }, { id: 'loop', from: 'b', to: 'b' }]);
    expect(l.states.map((s) => s.id).sort()).toEqual(['a', 'b', 'lonely']);
    expect(l.arrows).toHaveLength(2);
    // Nothing overlaps within a layer.
    const byLayer = new Map<number, typeof l.states>();
    for (const s of l.states) byLayer.set(s.layer, [...(byLayer.get(s.layer) ?? []), s]);
    for (const row of byLayer.values()) {
      const sorted = [...row].sort((p, q) => p.x - q.x);
      for (let i = 1; i < sorted.length; i++) expect(sorted[i].x).toBeGreaterThanOrEqual(sorted[i - 1].x + sorted[i - 1].w);
    }
    for (const s of l.states) expect(s.x + s.w).toBeLessThanOrEqual(l.width);
  });

  it('orders a layer by where its predecessors sit', () => {
    const l = layoutStatechart(
      [st('r1', { initial: true }), st('r2', { initial: true }), st('c2'), st('c1')],
      [{ id: 'a', from: 'r1', to: 'c1' }, { id: 'b', from: 'r2', to: 'c2' }]
    );
    const x = Object.fromEntries(l.states.map((s) => [s.id, s.x]));
    expect(x.c1).toBeLessThan(x.c2);
  });

  it('sizes a box to its label, within bounds', () => {
    expect(boxWidth('a')).toBe(70);
    expect(boxWidth('x'.repeat(100))).toBe(160);
  });
});
