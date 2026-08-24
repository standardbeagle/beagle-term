import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend, connectionListeners } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  connectionListeners: new Set<(change: unknown) => void>()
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
  onConnectionChange: vi.fn((handler: (change: unknown) => void) => {
    connectionListeners.add(handler);
    return () => connectionListeners.delete(handler);
  })
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { createDatabaseStore } from './database.svelte';
import { DEFAULT_RPC_TIMEOUT_MS } from './rpc';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** The payload of the nth `db:*` message the stores sent. */
function sentPayload(index: number): Record<string, string> {
  return mockSend.mock.calls[index][1] as Record<string, string>;
}

beforeEach(() => {
  mockSend.mockClear();
});

afterEach(() => {
  vi.useRealTimers();
});

/**
 * The message names and payload shapes asserted here are the ones `DbMessageHandler` actually
 * registers and replies with. The previous version of this test mocked the bus with the store own
 * invented vocabulary on both sides, so it passed while the feature could not have worked against
 * a real backend at all.
 */
describe('database store', () => {
  it('speaks the message names the backend registers', async () => {
    const store = createDatabaseStore('sm-1');
    const connecting = store.connect('/srv/data/app.db');

    const [type, payload] = mockSend.mock.calls[0];
    expect(type).toBe('db:connect');
    expect(payload).toMatchObject({
      sessionId: 'sm-1',
      path: '/srv/data/app.db',
      driver: 'sqlite',
      accessMode: 'readOnly'
    });

    emit('db:connect:result', {
      sessionId: 'sm-1',
      correlationId: (payload as Record<string, string>).correlationId,
      result: { connectionId: 'conn-7' },
      error: null
    });
    await connecting;
    expect(store.connectionId).toBe('conn-7');
    expect(store.loading).toBeNull();
    store.dispose();
  });

  it('keeps two stores independent when their replies interleave', async () => {
    const first = createDatabaseStore('sm-1');
    const second = createDatabaseStore('sm-2');
    const a = first.connect('/a.db');
    const b = second.connect('/b.db');

    const firstId = sentPayload(0).correlationId;
    const secondId = sentPayload(1).correlationId;

    // Second answers first — order on the wire is not the order of issue.
    emit('db:connect:result', {
      sessionId: 'sm-2',
      correlationId: secondId,
      result: { connectionId: 'conn-second' },
      error: null
    });
    await b;
    expect(second.connectionId).toBe('conn-second');
    expect(first.connectionId).toBeNull();

    emit('db:connect:result', {
      sessionId: 'sm-1',
      correlationId: firstId,
      result: { connectionId: 'conn-first' },
      error: null
    });
    await a;
    expect(first.connectionId).toBe('conn-first');
    first.dispose();
    second.dispose();
  });

  it('reports a structured capability error instead of treating it as data', async () => {
    const store = createDatabaseStore('sm-1');
    const connecting = store.connect('/a.db');
    emit('db:connect:result', {
      sessionId: 'sm-1',
      correlationId: sentPayload(0).correlationId,
      result: null,
      error: { kind: 'capabilityUnavailable', message: 'Database support unavailable' }
    });
    await connecting;

    expect(store.error).toBe('Database support unavailable');
    expect(store.connectionId).toBeNull();
    expect(store.loading).toBeNull();
    store.dispose();
  });

  it('stops loading when the backend goes silent, rather than spinning forever', async () => {
    vi.useFakeTimers();
    const store = createDatabaseStore('sm-1');
    const connecting = store.connect('/a.db');
    expect(store.loading).toBe('connect');

    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS + 1);
    await connecting;

    expect(store.loading).toBeNull();
    expect(store.error).toContain('no reply');
    store.dispose();
  });

  it('never sends db:detach — there is no such capability', () => {
    const store = createDatabaseStore('sm-1');
    void store.connect('/a.db');
    store.detach();
    expect(mockSend.mock.calls.map(([type]) => type)).not.toContain('db:detach');
    expect(store.connectionId).toBeNull();
    store.dispose();
  });

  it('ignores a query or schema request before a connection exists', async () => {
    const store = createDatabaseStore('sm-1');
    await store.query('select 1');
    await store.loadSchema();
    expect(mockSend).not.toHaveBeenCalled();
    store.dispose();
  });
});
