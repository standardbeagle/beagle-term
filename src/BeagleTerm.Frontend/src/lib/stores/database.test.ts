import { describe, expect, it, vi } from 'vitest';
import { createDatabaseStore } from './database.svelte';
import { on, send } from './messages';

// Compile-time contract: database messages cannot escape through the generic bus overloads.
if (false) {
  // @ts-expect-error db:connect requires the complete typed request payload
  send('db:connect', { sessionId: 'one' });
  // @ts-expect-error unknown db:* message names are rejected
  send('db:not-a-request', {});
  // @ts-expect-error response handlers receive the correlated typed payload
  on('db:connected', (payload: { handle: number }) => payload.handle);
}

function harness() {
  const handlers = new Map<string, Set<(payload: any) => void>>();
  const send = vi.fn();
  const bridge = { send, on: (type: string, handler: (payload: any) => void) => {
    const set = handlers.get(type) ?? new Set(); set.add(handler); handlers.set(type, set);
    return () => set.delete(handler);
  }} as any;
  return { bridge, send, emit: (type: string, payload: unknown) => handlers.get(type)?.forEach((handler) => handler(payload)), listenerCount: (type: string) => handlers.get(type)?.size ?? 0 };
}

describe('database store', () => {
  it('isolates correlated responses by session and clears disposable state', async () => {
    const { bridge, send, emit, listenerCount } = harness();
    const first = createDatabaseStore('one', bridge);
    const second = createDatabaseStore('two', bridge);
    first.connect('first'); second.connect('second');
    expect(listenerCount('db:connected')).toBe(2);
    const firstRequest = send.mock.calls[0][1];
    const secondRequest = send.mock.calls[1][1];
    expect(firstRequest.correlationId).toEqual(expect.any(String));

    emit('db:connected', { sessionId: 'two', correlationId: firstRequest.correlationId, handle: 'wrong' });
    expect(first.handle).toBeNull();
    emit('db:connected', { sessionId: 'one', correlationId: firstRequest.correlationId, handle: 'opaque-one' });
    emit('db:connected', { sessionId: 'two', correlationId: secondRequest.correlationId, handle: 'opaque-two' });
    await Promise.resolve();
    expect(first.handle).toBe('opaque-one'); expect(second.handle).toBe('opaque-two');

    first.dispose();
    expect(first.handle).toBeNull(); expect(second.handle).toBe('opaque-two');
    second.dispose();
  });

  it('surfaces CapabilityUnavailable distinctly and ignores unrelated errors', async () => {
    const { bridge, send, emit } = harness();
    const store = createDatabaseStore('one', bridge); store.connect('x');
    const request = send.mock.calls[0][1];
    emit('db:error', { sessionId: 'other', correlationId: request.correlationId, error: { code: 'DatabaseError', message: 'wrong' } });
    expect(store.error).toBeNull();
    emit('db:error', { sessionId: 'one', correlationId: request.correlationId, error: { code: 'CapabilityUnavailable', message: 'Database support unavailable' } });
    await Promise.resolve();
    expect(store.error?.code).toBe('CapabilityUnavailable');
    store.dispose();
  });
});
