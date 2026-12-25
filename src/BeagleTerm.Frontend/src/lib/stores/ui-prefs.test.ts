import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend, linkListeners, linkState } = vi.hoisted(() => ({
  linkState: { status: 'connected' },
  linkListeners: new Set<(change: { status: string }) => void>(),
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
  onConnectionChange: (listener: (change: { status: string }) => void) => {
    linkListeners.add(listener);
    return () => linkListeners.delete(listener);
  },
  getConnectionStatus: () => linkState.status,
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

function link(status: string) {
  linkState.status = status;
  for (const l of [...linkListeners]) l({ status });
}

const settle = () => new Promise((r) => setTimeout(r, 0));

const KEYS = ['sidebar.width', 'sidebar.collapsed'];

beforeEach(() => vi.spyOn(console, 'warn').mockImplementation(() => {}));

afterEach(() => {
  handlers.clear();
  mockSend.mockReset();
  linkState.status = 'connected';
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

  it('a link that drops during the load is waited out, and the key asked for again', async () => {
    const values: Array<[string, string | null]> = [];
    const listening = linkListeners.size;
    const done = loadUiPrefs(['sidebar.width'], (k, v) => values.push([k, v]), { signal: new AbortController().signal, label: 't' });
    link('disconnected');
    await settle();
    expect(mockSend.mock.calls.filter((c) => c[0] === 'ui:pref:get')).toHaveLength(1);

    mockSend.mockClear();
    link('connected');
    await settle();
    deliver('ui:pref:value', { correlationId: requestFor('sidebar.width'), key: 'sidebar.width', value: '250' });
    await expect(done).resolves.toBe(true);
    expect(values).toEqual([['sidebar.width', '250']]);
    expect(linkListeners.size).toBe(listening);
  });

  it('a load begun while the link is down outlives its deadline, and the key is asked for again when it is up', async () => {
    vi.useFakeTimers();
    link('connecting');
    const values: Array<[string, string | null]> = [];
    const done = loadUiPrefs(['sidebar.width'], (k, v) => values.push([k, v]), { signal: new AbortController().signal, label: 't' });
    await vi.advanceTimersByTimeAsync(DEFAULT_RPC_TIMEOUT_MS + 1);

    mockSend.mockClear();
    link('connected');
    await vi.advanceTimersByTimeAsync(0);
    deliver('ui:pref:value', { correlationId: requestFor('sidebar.width'), key: 'sidebar.width', value: '250' });
    await expect(done).resolves.toBe(true);
    expect(values).toEqual([['sidebar.width', '250']]);
  });

  it('a link that came up only during the wait is asked again too: what was sent before may be lost', async () => {
    vi.useFakeTimers();
    link('connecting');
    const done = loadUiPrefs(['sidebar.width'], () => {}, { signal: new AbortController().signal, label: 't' });
    link('connected');
    mockSend.mockClear();
    await vi.advanceTimersByTimeAsync(DEFAULT_RPC_TIMEOUT_MS + 1);
    deliver('ui:pref:value', { correlationId: requestFor('sidebar.width'), key: 'sidebar.width', value: '250' });
    await expect(done).resolves.toBe(true);
  });

  it('stops waiting for the link when the caller goes', async () => {
    const listening = linkListeners.size;
    const lifetime = new AbortController();
    const done = loadUiPrefs(['sidebar.width'], () => { throw new Error('nothing to apply'); }, { signal: lifetime.signal, label: 't' });
    link('disconnected');
    await settle();
    lifetime.abort();
    await expect(done).resolves.toBe(false);
    expect(linkListeners.size).toBe(listening);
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
