import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { loadUiPrefs } from './ui-prefs';
import { DEFAULT_RPC_TIMEOUT_MS, inFlightCount } from './rpc';

/**
 * The sidebar read its two prefs with bare `ui:pref:get` sends and a listener on every
 * `ui:pref:value`, with no deadline: a lost reply left `prefsLoaded` false for the whole session
 * and the listener alive for the component's. These pin the bounded, correlated version.
 */

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function requestFor(key: string): string {
  const call = mockSend.mock.calls.find((c) => c[0] === 'ui:pref:get' && c[1].key === key);
  expect(call).toBeDefined();
  return call![1].correlationId as string;
}

const KEYS = ['sidebar.width', 'sidebar.collapsed'];

beforeEach(() => vi.spyOn(console, 'warn').mockImplementation(() => {}));

afterEach(() => {
  handlers.clear();
  mockSend.mockReset();
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe('loadUiPrefs', () => {
  it('applies each answer and resolves complete once every key has answered', async () => {
    const values: Array<[string, string | null]> = [];
    const done = loadUiPrefs(KEYS, (k, v) => values.push([k, v]), { signal: new AbortController().signal, label: 't' });

    deliver('ui:pref:value', { correlationId: requestFor('sidebar.width'), key: 'sidebar.width', value: '250' });
    deliver('ui:pref:value', { correlationId: requestFor('sidebar.collapsed'), key: 'sidebar.collapsed', value: null });

    await expect(done).resolves.toBe(true);
    expect(values).toEqual([['sidebar.width', '250'], ['sidebar.collapsed', null]]);
    expect(inFlightCount()).toBe(0);
  });

  it("never takes another request's answer for its own", async () => {
    const values: Array<[string, string | null]> = [];
    void loadUiPrefs(['sidebar.width'], (k, v) => values.push([k, v]), { signal: new AbortController().signal, label: 't' });
    deliver('ui:pref:value', { correlationId: 'other', key: 'sidebar.width', value: '300' });
    deliver('ui:pref:value', { key: 'sidebar.width', value: '301' });
    await Promise.resolve();
    expect(values).toEqual([]);
    expect(inFlightCount()).toBe(1);
    deliver('ui:pref:value', { correlationId: requestFor('sidebar.width'), key: 'sidebar.width', value: '220' });
    await Promise.resolve();
  });

  it('resolves incomplete when one key fails, keeping the value that did answer', async () => {
    const values: Array<[string, string | null]> = [];
    const done = loadUiPrefs(KEYS, (k, v) => values.push([k, v]), { signal: new AbortController().signal, label: 't' });
    deliver('ui:pref:value', { correlationId: requestFor('sidebar.width'), key: 'sidebar.width', value: '250' });
    deliver('ui:pref:error', { correlationId: requestFor('sidebar.collapsed'), error: 'store unavailable' });
    await expect(done).resolves.toBe(false);
    expect(values).toEqual([['sidebar.width', '250']]);
    expect(console.warn).toHaveBeenCalledOnce();
  });

  it('resolves incomplete when the backend goes silent, instead of waiting forever', async () => {
    vi.useFakeTimers();
    const done = loadUiPrefs(KEYS, () => {}, { signal: new AbortController().signal, label: 't' });
    await vi.advanceTimersByTimeAsync(DEFAULT_RPC_TIMEOUT_MS + 1);
    await expect(done).resolves.toBe(false);
    expect(inFlightCount()).toBe(0);
    expect(handlers.get('ui:pref:value')?.size ?? 0).toBe(0);
  });

  it('an abort (component destroyed) resolves incomplete, applies nothing, and cancels on the backend', async () => {
    const controller = new AbortController();
    const onValue = vi.fn();
    const done = loadUiPrefs(KEYS, onValue, { signal: controller.signal, label: 't' });
    controller.abort();
    await expect(done).resolves.toBe(false);
    expect(onValue).not.toHaveBeenCalled();
    expect(mockSend.mock.calls.filter((c) => c[0] === 'rpc:cancel')).toHaveLength(2);
    expect(console.warn).not.toHaveBeenCalled();
  });
});
