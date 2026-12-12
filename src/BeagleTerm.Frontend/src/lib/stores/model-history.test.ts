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
    return () => handlers.get(type)?.delete(handler);
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { modelHistoryStore } from './model-history.svelte';
import { DEFAULT_RPC_TIMEOUT_MS } from './rpc';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** Correlation ids of every `ui:pref:get` sent for a key, in order. */
function getsFor(key: string): string[] {
  return mockSend.mock.calls
    .filter(([type, p]) => type === 'ui:pref:get' && p.key === key)
    .map(([, p]) => p.correlationId as string);
}

const KEY = 'model.history::acp:opencode';
const flush = () => vi.advanceTimersByTimeAsync(0);

beforeEach(() => {
  vi.useFakeTimers();
  mockSend.mockClear();
  modelHistoryStore.initialize();
});

afterEach(() => {
  modelHistoryStore.cleanup();
  vi.useRealTimers();
});

describe('modelHistoryStore load', () => {
  it('loads a provider once and serves the stored history', async () => {
    expect(modelHistoryStore.get('acp:opencode')).toEqual([]);
    modelHistoryStore.get('acp:opencode');
    const ids = getsFor(KEY);
    expect(ids).toHaveLength(1);

    emit('ui:pref:value', {
      key: KEY,
      value: JSON.stringify([{ id: 'gpt-5', usedAt: 1 }]),
      correlationId: ids[0]
    });
    await flush();

    expect(modelHistoryStore.get('acp:opencode').map((e) => e.id)).toEqual(['gpt-5']);
    expect(getsFor(KEY)).toHaveLength(1);
  });

  it('asks again on the next use after a reply was lost, instead of staying "requested" forever', async () => {
    modelHistoryStore.get('acp:opencode');
    expect(getsFor(KEY)).toHaveLength(1);

    // No reply at all: the silence deadline settles the request.
    await vi.advanceTimersByTimeAsync(DEFAULT_RPC_TIMEOUT_MS + 1);
    expect(modelHistoryStore.get('acp:opencode')).toEqual([]);

    const ids = getsFor(KEY);
    expect(ids).toHaveLength(2);
    emit('ui:pref:value', {
      key: KEY,
      value: JSON.stringify([{ id: 'claude', usedAt: 2 }]),
      correlationId: ids[1]
    });
    await flush();
    expect(modelHistoryStore.get('acp:opencode').map((e) => e.id)).toEqual(['claude']);
  });

  it('asks again after an error reply', async () => {
    modelHistoryStore.get('acp:opencode');
    emit('ui:pref:error', { error: 'boom', correlationId: getsFor(KEY)[0] });
    await flush();

    modelHistoryStore.get('acp:opencode');
    expect(getsFor(KEY)).toHaveLength(2);
  });

  it('does not re-request while a load is still in flight', () => {
    modelHistoryStore.get('acp:opencode');
    modelHistoryStore.get('acp:opencode');
    modelHistoryStore.get('acp:opencode');
    expect(getsFor(KEY)).toHaveLength(1);
  });

  it('treats a corrupt stored value as no history, and does not retry it', async () => {
    modelHistoryStore.get('acp:opencode');
    emit('ui:pref:value', { key: KEY, value: '{not json', correlationId: getsFor(KEY)[0] });
    await flush();

    expect(modelHistoryStore.get('acp:opencode')).toEqual([]);
    expect(getsFor(KEY)).toHaveLength(1);
  });

  it('drops a reply that lands after cleanup', async () => {
    modelHistoryStore.get('acp:opencode');
    const [id] = getsFor(KEY);
    modelHistoryStore.cleanup();

    emit('ui:pref:value', {
      key: KEY,
      value: JSON.stringify([{ id: 'late', usedAt: 1 }]),
      correlationId: id
    });
    await flush();

    mockSend.mockClear();
    // A fresh read is issued (the store was reset), and the late reply did not land.
    expect(modelHistoryStore.get('acp:opencode')).toEqual([]);
    expect(getsFor(KEY)).toHaveLength(1);
  });
});
