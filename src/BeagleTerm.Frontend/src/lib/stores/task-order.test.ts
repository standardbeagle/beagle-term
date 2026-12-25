import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { applyOrder, taskOrderStore, KEY_TASK_ORDER } from './task-order.svelte';

const t = (...ids: string[]) => ids.map((id) => ({ id }));
const ids = (xs: { id: string }[]) => xs.map((x) => x.id);

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function getId(): string {
  const call = mockSend.mock.calls.findLast(
    ([type, p]) => type === 'ui:pref:get' && (p as { key: string }).key === KEY_TASK_ORDER
  );
  return (call![1] as { correlationId: string }).correlationId;
}

async function reply(value: string | null) {
  emit('ui:pref:value', { key: KEY_TASK_ORDER, value, correlationId: getId() });
  await vi.advanceTimersByTimeAsync(0);
}

const writes = () =>
  mockSend.mock.calls.filter((c) => c[0] === 'ui:pref:set' && (c[1] as { key: string }).key === KEY_TASK_ORDER);

beforeEach(() => {
  vi.useFakeTimers();
  taskOrderStore.cleanup();
  handlers.clear();
  mockSend.mockClear();
});

afterEach(() => {
  taskOrderStore.cleanup();
  vi.useRealTimers();
});

describe('applyOrder', () => {
  it('puts named tasks in the given order and the rest after them, in their own order', () => {
    expect(ids(applyOrder(t('a', 'b', 'c', 'd'), ['c', 'a']))).toEqual(['c', 'a', 'b', 'd']);
  });

  it('skips ids whose task is gone and keeps every task (it never adds or drops one)', () => {
    expect(ids(applyOrder(t('a', 'b'), ['gone', 'b']))).toEqual(['b', 'a']);
    expect(ids(applyOrder(t('a', 'b'), undefined))).toEqual(['a', 'b']);
  });
});

describe('taskOrderStore', () => {
  it('orders a desktop\'s tasks the way they were dragged, per desktop', async () => {
    taskOrderStore.initialize();
    await reply(null);
    taskOrderStore.reorder('d1', ['b', 'a']);
    expect(ids(taskOrderStore.ordered('d1', t('a', 'b')))).toEqual(['b', 'a']);
    expect(ids(taskOrderStore.ordered('d2', t('a', 'b')))).toEqual(['a', 'b']);
    const saved = JSON.parse((writes().at(-1)![1] as { value: string }).value);
    expect(saved).toEqual({ d1: ['b', 'a'] });
  });

  it('reads the stored order back, and does not write before it has arrived', async () => {
    taskOrderStore.initialize();
    await reply(JSON.stringify({ d1: ['b', 'a'], junk: 5 }));
    expect(ids(taskOrderStore.ordered('d1', t('a', 'b', 'c')))).toEqual(['b', 'a', 'c']);
    expect(writes()).toHaveLength(0);
  });

  it('an order made before the stored one arrived stands, beside the other desktops\' stored ones, and is saved then', async () => {
    taskOrderStore.initialize();
    taskOrderStore.reorder('d1', ['c', 'a']);
    taskOrderStore.forgetDesktop('d3');
    expect(writes()).toHaveLength(0);
    await reply(JSON.stringify({ d1: ['b', 'a'], d2: ['y', 'x'], d3: ['gone'] }));
    expect(ids(taskOrderStore.ordered('d1', t('a', 'b', 'c')))).toEqual(['c', 'a', 'b']);
    expect(writes()).toHaveLength(1);
    expect(JSON.parse((writes()[0][1] as { value: string }).value)).toEqual({ d1: ['c', 'a'], d2: ['y', 'x'] });
  });

  it('a stored order that could not be read is never written over; the next change asks for it again', async () => {
    taskOrderStore.initialize();
    emit('ui:pref:error', { error: 'boom', correlationId: getId() });
    await vi.advanceTimersByTimeAsync(0);
    taskOrderStore.reorder('d1', ['a']);
    expect(writes()).toHaveLength(0);
    await reply(JSON.stringify({ d2: ['y'] }));
    expect(JSON.parse((writes()[0][1] as { value: string }).value)).toEqual({ d1: ['a'], d2: ['y'] });
  });

  it('a corrupt stored value reads as no order', async () => {
    taskOrderStore.initialize();
    await reply('{not json');
    expect(ids(taskOrderStore.ordered('d1', t('a', 'b')))).toEqual(['a', 'b']);
  });

  it('forgets a desktop that is gone', async () => {
    taskOrderStore.initialize();
    await reply(JSON.stringify({ d1: ['b', 'a'] }));
    taskOrderStore.forgetDesktop('d1');
    expect(ids(taskOrderStore.ordered('d1', t('a', 'b')))).toEqual(['a', 'b']);
    expect(JSON.parse((writes().at(-1)![1] as { value: string }).value)).toEqual({});
  });
});
