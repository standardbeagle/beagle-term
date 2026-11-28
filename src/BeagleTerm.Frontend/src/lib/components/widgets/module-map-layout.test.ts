import { describe, it, expect } from 'vitest';
import type { CodeModuleEdge, CodeModuleNode } from '$lib/stores/code-intel.svelte';
import { fitView, layoutModuleMap, neighbourhood, radiusFor, zoomAt } from './module-map-layout';

const node = (id: string, loc = 100, symbols = 10): CodeModuleNode =>
  ({ id, path: `/r/${id}`, name: id, language: 'ts', files: 1, symbols, loc });
const edge = (from: string, to: string, kind: 'import' | 'call' = 'import', weight = 1): CodeModuleEdge =>
  ({ from, to, kind, weight });

const byId = (l: ReturnType<typeof layoutModuleMap>) => new Map(l.modules.map((m) => [m.id, m]));

describe('layoutModuleMap', () => {
  it('puts an importer above what it imports', () => {
    const l = byId(layoutModuleMap([node('app'), node('lib'), node('util')], [edge('app', 'lib'), edge('lib', 'util')]));
    expect(l.get('app')!.layer).toBe(0);
    expect(l.get('lib')!.layer).toBe(1);
    expect(l.get('util')!.layer).toBe(2);
    expect(l.get('app')!.y).toBeLessThan(l.get('lib')!.y);
  });

  it('layers by longest path', () => {
    const l = byId(layoutModuleMap([node('a'), node('b'), node('c')], [edge('a', 'b'), edge('b', 'c'), edge('a', 'c')]));
    expect(l.get('c')!.layer).toBe(2);
  });

  it('breaks cycles: still lays out, and marks the closing edge back', () => {
    const out = layoutModuleMap([node('a'), node('b'), node('c')], [edge('a', 'b'), edge('b', 'c'), edge('c', 'a')]);
    expect(out.modules).toHaveLength(3);
    expect(out.edges.filter((e) => e.back)).toHaveLength(1);
    expect(out.edges.every((e) => e.d.startsWith('M'))).toBe(true);
  });

  it('puts modules with no edges on their own last row', () => {
    const l = byId(layoutModuleMap([node('a'), node('b'), node('lonely')], [edge('a', 'b')]));
    expect(l.get('lonely')!.isolated).toBe(true);
    expect(l.get('lonely')!.layer).toBe(2);
  });

  it('filters edges by kind', () => {
    const nodes = [node('a'), node('b')];
    const edges = [edge('a', 'b', 'call')];
    expect(layoutModuleMap(nodes, edges, { kinds: ['import'] }).edges).toHaveLength(0);
    expect(layoutModuleMap(nodes, edges, { kinds: ['call'] }).edges).toHaveLength(1);
  });

  it('merges parallel edges of one kind and drops self and dangling edges', () => {
    const out = layoutModuleMap([node('a'), node('b')], [edge('a', 'b', 'import', 2), edge('a', 'b', 'import', 3), edge('a', 'a'), edge('a', 'zz')]);
    expect(out.edges).toEqual([expect.objectContaining({ from: 'a', to: 'b', weight: 5 })]);
  });

  it('keeps the largest maxNodes modules and counts the rest', () => {
    const out = layoutModuleMap([node('s', 1), node('m', 50), node('l', 500)], [], { maxNodes: 2 });
    expect(out.modules.map((m) => m.id).sort()).toEqual(['l', 'm']);
    expect(out.omitted).toBe(1);
  });

  it('sizes nodes by the chosen metric', () => {
    const nodes = [node('big', 1000, 1), node('small', 10, 100)];
    const byLoc = byId(layoutModuleMap(nodes, []));
    const bySym = byId(layoutModuleMap(nodes, [], { sizeBy: 'symbols' }));
    expect(byLoc.get('big')!.r).toBeGreaterThan(byLoc.get('small')!.r);
    expect(bySym.get('small')!.r).toBeGreaterThan(bySym.get('big')!.r);
  });

  it('is deterministic regardless of input order', () => {
    const nodes = [node('a'), node('b'), node('c'), node('d')];
    const edges = [edge('a', 'c'), edge('b', 'd'), edge('a', 'd')];
    const one = layoutModuleMap(nodes, edges);
    const two = layoutModuleMap([...nodes].reverse(), [...edges].reverse());
    expect(two).toEqual(one);
  });

  it('nodes never overlap within a row, and fit the reported size', () => {
    const nodes = Array.from({ length: 12 }, (_, i) => node(`n${i}`, (i + 1) * 100));
    const edges = nodes.slice(1).map((n) => edge('n0', n.id));
    const out = layoutModuleMap(nodes, edges);
    const rows = new Map<number, typeof out.modules>();
    for (const m of out.modules) rows.set(m.layer, [...(rows.get(m.layer) ?? []), m]);
    for (const row of rows.values()) {
      const sorted = [...row].sort((a, b) => a.x - b.x);
      for (let i = 1; i < sorted.length; i++) expect(sorted[i].x - sorted[i].r).toBeGreaterThanOrEqual(sorted[i - 1].x + sorted[i - 1].r);
    }
    for (const m of out.modules) {
      expect(m.x + m.r).toBeLessThanOrEqual(out.width);
      expect(m.y + m.r).toBeLessThanOrEqual(out.height);
    }
  });

  it('an empty graph is an empty layout', () => {
    expect(layoutModuleMap([], [])).toMatchObject({ modules: [], edges: [], omitted: 0, height: 0 });
  });
});

describe('helpers', () => {
  it('radiusFor is sqrt-scaled between the bounds', () => {
    expect(radiusFor(0, 100, 8, 30)).toBe(8);
    expect(radiusFor(100, 100, 8, 30)).toBe(30);
    expect(radiusFor(25, 100, 8, 30)).toBe(19);
    expect(radiusFor(5, 0, 8, 30)).toBe(8);
  });

  it('neighbourhood is one hop either way', () => {
    expect([...neighbourhood([edge('a', 'b'), edge('c', 'a'), edge('b', 'd')], 'a')].sort()).toEqual(['a', 'b', 'c']);
  });

  it('zoomAt keeps the point under the cursor fixed and clamps', () => {
    const v = zoomAt({ x: 0, y: 0, k: 1 }, 100, 50, 2);
    expect(v.k).toBe(2);
    // World point under (100,50) before: (100,50); after: (100 - v.x)/k
    expect((100 - v.x) / v.k).toBeCloseTo(100);
    expect((50 - v.y) / v.k).toBeCloseTo(50);
    expect(zoomAt({ x: 0, y: 0, k: 1 }, 0, 0, 100).k).toBe(4);
    expect(zoomAt({ x: 0, y: 0, k: 1 }, 0, 0, 0.001).k).toBe(0.2);
  });

  it('fitView centres and never enlarges past 1', () => {
    expect(fitView(100, 100, 400, 200)).toEqual({ k: 1, x: 150, y: 50 });
    const v = fitView(800, 400, 400, 400);
    expect(v.k).toBe(0.5);
    expect(v.x).toBe(0);
    expect(fitView(0, 0, 10, 10)).toEqual({ x: 0, y: 0, k: 1 });
  });
});
