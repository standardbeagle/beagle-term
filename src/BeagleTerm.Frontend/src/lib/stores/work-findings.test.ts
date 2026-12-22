import { describe, it, expect, vi, beforeEach } from 'vitest';

type Handler = (payload: Record<string, unknown>) => void;
const bus = vi.hoisted(() => ({ sent: [] as { type: string; payload: Record<string, unknown> }[], handlers: new Map<string, Set<Handler>>() }));
vi.mock('./messages', () => ({
  send: (type: string, payload: Record<string, unknown>) => { bus.sent.push({ type, payload }); return true; },
  on: (type: string, h: Handler) => {
    const set = bus.handlers.get(type) ?? new Set();
    bus.handlers.set(type, set.add(h));
    return () => set.delete(h);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { backgroundCommands } from './background-commands.svelte';
import { workFindings, type FailedCheck } from './work-findings.svelte';

const emit = (type: string, payload: Record<string, unknown>) => { for (const h of [...(bus.handlers.get(type) ?? [])]) h(payload); };
const asks = () => bus.sent.filter((m) => m.type === 'process:describe-work').map((m) => m.payload);
const settle = () => new Promise((r) => setTimeout(r, 0));
const check: FailedCheck = { id: 'b-test', ask: { sessionManagerId: 'sm-1', command: 'pytest', cwd: '/srv/shop', job: false } };
const line = (content: string) => ({ type: 'text', block: { content, stream: 'stdout', timestamp: 0 } });
const output = (outputs: unknown[], droppedOutputCount = 0) => emit('background:output', { processId: 'b-test', outputs, droppedOutputCount });
const answer = (i: number, findings: unknown) =>
  emit('process:describe-work:result', { correlationId: asks()[i].correlationId, result: { kinds: {}, findings: { 0: findings } } });

beforeEach(() => {
  workFindings.reset();
  backgroundCommands.reset();
  bus.sent.length = 0;
  backgroundCommands.start();
});

describe('workFindings', () => {
  it('reads the output of a failed check and says what its host counted in it', async () => {
    workFindings.note([check]);
    expect(bus.sent.filter((m) => m.type === 'getBackgroundOutput')).toHaveLength(1);
    expect(asks()).toEqual([]);
    output([line('= 2 failed, 3 passed in 1.2s =\n')]);
    workFindings.note([check]);
    workFindings.note([check]);
    expect(asks()).toHaveLength(1);
    expect(asks()[0]).toMatchObject({ sessionManagerId: 'sm-1', items: [{ command: 'pytest', cwd: '/srv/shop', output: '= 2 failed, 3 passed in 1.2s =\n' }] });
    expect(workFindings.of('b-test')).toBeNull();
    answer(0, { failed: 2, errors: 0 });
    await settle();
    expect(workFindings.of('b-test')).toBe('2 failed');
  });

  it('asks again when the last lines come after the end, and the late answer to the first does not count', async () => {
    workFindings.note([check]);
    output([line('FAILED a\n')], 40);
    workFindings.note([check]);
    emit('background:output:stream', { processId: 'b-test', output: line('= 2 failed =\n') });
    workFindings.note([check]);
    expect(asks()).toHaveLength(2);
    expect((asks()[1].items as { outputCut?: boolean }[])[0].outputCut).toBe(true);
    answer(1, { failed: 2 });
    answer(0, { failed: 1 });
    await settle();
    expect(workFindings.of('b-test')).toBe('2 failed');
  });

  it('says nothing when the host counted nothing, and forgets a run that is gone', async () => {
    workFindings.note([check]);
    output([line('boom\n')]);
    workFindings.note([check]);
    answer(0, undefined);
    await settle();
    expect(workFindings.of('b-test')).toBeNull();
    output([line('= 1 failed =\n'), line('x')]);
    workFindings.note([check]);
    answer(1, { failed: 1 });
    await settle();
    expect(workFindings.of('b-test')).toBe('1 failed');
    workFindings.note([]);
    expect(workFindings.of('b-test')).toBeNull();
  });
});
