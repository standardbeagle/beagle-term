import { describe, it, expect, vi, beforeEach } from 'vitest';
import { messageBridge, on, send } from './messages';

/** Simulate an incoming message by calling the private handleIncomingMessage. */
function simulateIncoming(type: string, payload: unknown) {
  (messageBridge as any).handleIncomingMessage(
    JSON.stringify({ type, payload })
  );
}

describe('MessageBridge', () => {
  beforeEach(() => {
    // Clear all registered handlers between tests
    (messageBridge as any).handlers.clear();
  });

  it('on(type, handler) subscribes and handler receives payload', () => {
    const handler = vi.fn();
    on('test:message', handler);

    simulateIncoming('test:message', { value: 42 });

    expect(handler).toHaveBeenCalledOnce();
    expect(handler).toHaveBeenCalledWith({ value: 42 });
  });

  it('send(type, payload) serializes without crashing when no backend', () => {
    // In Node test environment, window is undefined so send() returns early.
    // Verify it does not throw.
    expect(() => send('test:send', { data: 'hello' })).not.toThrow();
  });

  it('handler receives deserialized payload from JSON string', () => {
    const handler = vi.fn();
    on('data:update', handler);

    // Simulate raw JSON string (as WebSocket would deliver)
    (messageBridge as any).handleIncomingMessage(
      JSON.stringify({ type: 'data:update', payload: { items: [1, 2, 3] } })
    );

    expect(handler).toHaveBeenCalledWith({ items: [1, 2, 3] });
  });

  it('unsubscribe function returned by on() removes the handler', () => {
    const handler = vi.fn();
    const unsubscribe = on('test:unsub', handler);

    simulateIncoming('test:unsub', 'first');
    expect(handler).toHaveBeenCalledOnce();

    unsubscribe();

    simulateIncoming('test:unsub', 'second');
    expect(handler).toHaveBeenCalledOnce(); // still 1 -- not called again
  });

  it('multiple handlers for the same type all fire', () => {
    const handler1 = vi.fn();
    const handler2 = vi.fn();
    const handler3 = vi.fn();

    on('multi:event', handler1);
    on('multi:event', handler2);
    on('multi:event', handler3);

    simulateIncoming('multi:event', 'payload');

    expect(handler1).toHaveBeenCalledOnce();
    expect(handler2).toHaveBeenCalledOnce();
    expect(handler3).toHaveBeenCalledOnce();
    expect(handler1).toHaveBeenCalledWith('payload');
    expect(handler2).toHaveBeenCalledWith('payload');
    expect(handler3).toHaveBeenCalledWith('payload');
  });

  it('handler for a different type does NOT fire', () => {
    const handler = vi.fn();
    on('type:a', handler);

    simulateIncoming('type:b', 'wrong-type');

    expect(handler).not.toHaveBeenCalled();
  });

  it('send with no subscribers does not crash', () => {
    // No handlers registered for this type -- simulate incoming to verify no error
    expect(() => simulateIncoming('orphan:message', { lonely: true })).not.toThrow();
  });
});
