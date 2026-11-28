import { describe, it, expect } from 'vitest';
import { renderableExecutions } from './desktop-executions';
import type { Execution } from '$lib/types';

const block = (id: string, opts: { pty?: boolean; done?: boolean } = {}): Execution =>
  ({
    id, command: id, sessionId: 's', startTime: new Date(),
    ...(opts.done ? { endTime: new Date() } : {}),
    outputs: opts.pty ? [{ type: 'pty', attachSessionId: id }] : []
  }) as unknown as Execution;

const table: Record<string, Execution[]> = {
  a: [block('a1'), block('a2', { pty: true })],
  b: [block('b1', { pty: true }), block('b2', { pty: true, done: true }), block('b3')]
};
const of = (id: string) => table[id];

describe('renderableExecutions', () => {
  it('shows the foreground process whole and parks only the live terminals of the others', () => {
    const r = renderableExecutions(['a', 'b'], 'a', of);
    expect(r.map((x) => [x.execution.id, x.parked])).toEqual([['a1', false], ['a2', false], ['b1', true]]);
  });

  it('a live terminal keeps its place when the foreground changes', () => {
    const before = renderableExecutions(['a', 'b'], 'a', of).filter((x) => x.execution.id === 'b1');
    const after = renderableExecutions(['a', 'b'], 'b', of);
    expect(after.map((x) => [x.execution.id, x.parked])).toEqual([['a2', true], ['b1', false], ['b2', false], ['b3', false]]);
    expect(before[0].parked).toBe(true);
  });

  it('renders nothing without a foreground process', () => {
    expect(renderableExecutions(['a', 'b'], null, of)).toEqual([]);
  });
});

describe('pane layout', () => {
  it('shows every pane whole, each keyed by its process, and parks nothing of them', () => {
    const r = renderableExecutions(['a', 'b'], 'a', of, ['a', 'b']);
    expect(r.map((x) => [x.execution.id, x.parked, x.pane])).toEqual([
      ['a1', false, 'a'], ['a2', false, 'a'],
      ['b1', false, 'b'], ['b2', false, 'b'], ['b3', false, 'b']
    ]);
  });

  it('keeps panes keyed by process, so focusing another pane moves nothing', () => {
    const a = renderableExecutions(['a', 'b'], 'a', of, ['a', 'b']);
    const b = renderableExecutions(['a', 'b'], 'b', of, ['a', 'b']);
    expect(b.map((x) => [x.execution.id, x.pane])).toEqual(a.map((x) => [x.execution.id, x.pane]));
  });

  it('parks a process outside the layout only by its live terminals', () => {
    const t: Record<string, Execution[]> = { ...table, c: [block('c1', { pty: true }), block('c2')] };
    const r = renderableExecutions(['a', 'b', 'c'], 'a', (id) => t[id], ['a', 'b']);
    expect(r.filter((x) => x.processId === 'c').map((x) => [x.execution.id, x.pane])).toEqual([['c1', 'parked']]);
  });

  it('lays out six panes at once', () => {
    const ids = ['p1', 'p2', 'p3', 'p4', 'p5', 'p6'];
    const r = renderableExecutions(ids, 'p3', (id) => [block(id + 'x', { pty: true })], ids);
    expect(r.map((x) => x.pane)).toEqual(ids);
    expect(r.every((x) => !x.parked)).toBe(true);
  });

  it('is no layout with fewer than two panes or without the foreground among them', () => {
    const single = (x: { pane: string }) => x.pane === 'main' || x.pane === 'parked';
    expect(renderableExecutions(['a', 'b'], 'a', of, ['a']).every(single)).toBe(true);
    expect(renderableExecutions(['a', 'b', 'c'], 'c', (id) => table[id] ?? [], ['a', 'b']).every(single)).toBe(true);
  });
});
