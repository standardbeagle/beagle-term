import { describe, it, expect } from 'vitest';
import { effectiveSplit, paneOf, renderableExecutions } from './desktop-executions';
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

describe('split', () => {
  it('shows the partner whole beside the foreground, each in its own pane, and parks nothing of either', () => {
    const r = renderableExecutions(['a', 'b'], 'a', of, 'b');
    expect(r.map((x) => [x.execution.id, x.parked, x.pane])).toEqual([
      ['a1', false, 'main'], ['a2', false, 'main'],
      ['b1', false, 'split'], ['b2', false, 'split'], ['b3', false, 'split']
    ]);
  });

  it('keeps panes positional, so focusing the other process swaps nothing', () => {
    const r = renderableExecutions(['a', 'b'], 'b', of, 'a');
    expect(r.filter((x) => x.processId === 'a').every((x) => x.pane === 'main')).toBe(true);
    expect(r.filter((x) => x.processId === 'b').every((x) => x.pane === 'split')).toBe(true);
    expect(paneOf(['a', 'b'], 'b', 'a', 'a')).toBe('main');
  });

  it('parks a third process only by its live terminals', () => {
    const t: Record<string, Execution[]> = { ...table, c: [block('c1', { pty: true }), block('c2')] };
    const r = renderableExecutions(['a', 'b', 'c'], 'a', (id) => t[id], 'b');
    expect(r.filter((x) => x.processId === 'c').map((x) => [x.execution.id, x.pane])).toEqual([['c1', 'parked']]);
  });

  it('is not a split when the partner is the foreground, is gone, or there is no foreground', () => {
    expect(effectiveSplit(['a', 'b'], 'a', 'a')).toBeNull();
    expect(effectiveSplit(['a', 'b'], 'a', 'zzz')).toBeNull();
    expect(effectiveSplit(['a', 'b'], null, 'b')).toBeNull();
    expect(renderableExecutions(['a', 'b'], 'a', of, 'zzz').every((x) => x.pane !== 'split')).toBe(true);
  });
});
