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
