import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { messageBridge, on, send, discardQueued } from './messages';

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

  /**
   * Sends during the reconnect gap are queued for replay. The RPC layer fails its in-flight
   * requests the moment the link drops, so a queued request it has settled must NOT be replayed —
   * the caller was told it failed, and a reply to it would match nothing.
   */
  describe('reconnect-gap queue', () => {
    const bridge = messageBridge as any;

    beforeEach(() => {
      bridge.pendingMessages = [];
      // Dev mode during the gap: a window with no native bridge, and the socket nulled.
      (globalThis as any).window = {};
      bridge.ws = null;
    });

    afterEach(() => {
      delete (globalThis as any).window;
      bridge.pendingMessages = [];
    });

    it('queues a send while the socket is down', () => {
      send('demo:a', { correlationId: 'c-1' });
      expect(bridge.queuedCount()).toBe(1);
    });

    it('withdraws a queued request by correlation id and leaves the rest', () => {
      send('demo:a', { correlationId: 'c-1' });
      send('demo:b', { requestId: 'c-2' });
      send('pty:data', { data: 'x' });

      discardQueued('c-1');

      expect(bridge.queuedCount()).toBe(2);
      const remaining = bridge.pendingMessages.map((m: { json: string }) => JSON.parse(m.json).type);
      expect(remaining).toEqual(['demo:b', 'pty:data']);
    });

    it('matches under either id spelling', () => {
      send('demo:b', { requestId: 'c-2' });
      discardQueued('c-2');
      expect(bridge.queuedCount()).toBe(0);
    });

    it('ignores a discard for an id that is not queued', () => {
      send('pty:data', { data: 'x' });
      discardQueued('nope');
      expect(bridge.queuedCount()).toBe(1);
    });
  });
});

// The page's link to Photino's native bridge. MessageBridge is constructed once at import, so each
// case builds a fresh one (the class is not exported) against a stubbed window.
describe('MessageBridge on Photino', () => {
  const Bridge = (messageBridge as any).constructor as new () => any;
  let savedWindow: unknown;

  beforeEach(() => {
    savedWindow = (globalThis as any).window;
  });
  afterEach(() => {
    (globalThis as any).window = savedWindow;
  });

  it('WebKit (Linux, macOS): registers through external.receiveMessage, and replies reach handlers', () => {
    // Photino.Native's own script on WebKit: receiveMessage pushes the callback, the native side calls them.
    const callbacks: Array<(m: string) => void> = [];
    (globalThis as any).window = {
      external: { sendMessage: vi.fn(), receiveMessage: (cb: (m: string) => void) => callbacks.push(cb) },
      location: { reload: vi.fn() },
    };
    const bridge = new Bridge();
    const handler = vi.fn();
    bridge.on('test:reply', handler);

    expect(callbacks).toHaveLength(1);
    callbacks.forEach((cb) => cb(JSON.stringify({ type: 'test:reply', payload: { ok: true } })));
    expect(handler).toHaveBeenCalledWith({ ok: true });
  });

  it('WebView2 (Windows): listens on chrome.webview once, not through receiveMessage as well', () => {
    const listeners: Array<(e: { data: string }) => void> = [];
    const receiveMessage = vi.fn();
    (globalThis as any).window = {
      external: { sendMessage: vi.fn(), receiveMessage },
      chrome: { webview: { addEventListener: (_: string, l: (e: { data: string }) => void) => listeners.push(l) } },
      location: { reload: vi.fn() },
    };
    const bridge = new Bridge();
    const handler = vi.fn();
    bridge.on('test:reply', handler);

    expect(receiveMessage).not.toHaveBeenCalled();
    expect(listeners).toHaveLength(1);
    listeners[0]({ data: JSON.stringify({ type: 'test:reply', payload: 1 }) });
    expect(handler).toHaveBeenCalledOnce();
  });
});
