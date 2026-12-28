import { describe, it, expect, vi, beforeEach, afterEach, type Mock } from 'vitest';
import { messageBridge, on, onSendRefused, send, discardQueued } from './messages';
import { tryRequest } from './rpc';
import type { SendRefusal } from './late-delivery';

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

      expect(discardQueued('c-1')).toBe(true);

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
      expect(discardQueued('nope')).toBe(false);
      expect(bridge.queuedCount()).toBe(1);
    });
  });

  /**
   * The browser-served page whose link is down: what may arrive late is held, what acts on a
   * moment is refused at once, and nothing refused is ever replayed.
   */
  describe('link down after a first connect', () => {
    const bridge = messageBridge as any;
    const OPEN = 1;
    let sockets: Array<{ readyState: number; sent: string[]; onopen?: () => void; onclose?: () => void }>;
    let offRefused: (() => void) | undefined;
    let refusals: SendRefusal[];

    beforeEach(() => {
      vi.useFakeTimers();
      sockets = [];
      class FakeSocket {
        static OPEN = OPEN;
        static CONNECTING = 0;
        readyState = 0;
        sent: string[] = [];
        constructor() { sockets.push(this); }
        send(json: string) { this.sent.push(json); }
        close() { this.readyState = 3; }
      }
      vi.stubGlobal('window', { location: { protocol: 'http:', host: 'page.test' } });
      vi.stubGlobal('WebSocket', FakeSocket);
      bridge.pendingMessages = [];
      bridge.hasConnectedBefore = false;
      refusals = [];
      offRefused = onSendRefused((r) => refusals.push(r));
      bridge.connectWebSocket();
    });

    afterEach(() => {
      offRefused?.();
      bridge.ws = null;
      bridge.pendingMessages = [];
      bridge.hasConnectedBefore = false;
      vi.useRealTimers();
      vi.unstubAllGlobals();
    });

    const open = () => { const s = sockets.at(-1)!; s.readyState = OPEN; s.onopen!(); return s; };
    const drop = () => { const s = sockets.at(-1)!; s.readyState = 3; s.onclose!(); };
    const typesOn = (s: { sent: string[] }) =>
      s.sent.map((j) => JSON.parse(j).type).filter((t) => t !== 'config:trace:subscribe');

    it('never sends what was typed or killed while it was down, and says so at once', async () => {
      open();
      drop();
      const errors = vi.fn();
      on('process:error', errors);

      expect(send('process:input', { processId: 'p', data: 'cm0=', correlationId: 'c-in' })).toBe('refused');
      expect(send('process:kill', { processId: 'p', correlationId: 'c-kill' })).toBe('refused');
      await Promise.resolve();
      await vi.advanceTimersByTimeAsync(10 * 3600_000);
      const back = open();

      expect(typesOn(back)).toEqual([]);
      expect(errors.mock.calls.map(([p]) => [p.correlationId, p.code])).toEqual([['c-in', 'link-down'], ['c-kill', 'link-down']]);
      expect(refusals.map((r) => [r.type, r.tellUser])).toEqual([['process:input', true], ['process:kill', true]]);
    });

    it('delivers what is safe late, in order', () => {
      open();
      drop();
      expect(send('desktop:rename', { id: 'd', name: 'a' })).toBe('queued');
      send('sm:exec', { executionId: 'e', command: 'rm x' });
      send('ui:pref:set', { key: 'k', value: 'v' });
      send('desktop:rename', { id: 'd', name: 'b' });
      vi.advanceTimersByTime(2000);
      const back = open();
      expect(typesOn(back)).toEqual(['desktop:rename', 'ui:pref:set', 'desktop:rename']);
      expect(JSON.parse(back.sent[2]).payload.name).toBe('b');
    });

    it('refuses a type nobody has classified', () => {
      open();
      drop();
      expect(send('brand:new', {})).toBe('refused');
    });

    it('holds everything for the first connect', () => {
      expect(send('brand:new', {})).toBe('queued');
      expect(typesOn(open())).toEqual(['brand:new']);
    });

    it('reports a full hold to the caller and keeps what it already promised', async () => {
      open();
      drop();
      for (let i = 0; i < 1000; i++) expect(send('ui:pref:set', { key: `k${i}` })).toBe('queued');
      expect(send('ui:pref:set', { key: 'one too many' })).toBe('full');
      await Promise.resolve();
      expect(refusals).toEqual([{ type: 'ui:pref:set', outcome: 'full', tellUser: true }]);
      vi.advanceTimersByTime(2000);
      const back = open();
      expect(typesOn(back)).toHaveLength(1000);
      expect(JSON.parse(back.sent[0]).payload.key).toBe('k0');
    });

    it('fails a request that may not arrive late at once, through its own caller', async () => {
      open();
      drop();
      const outcome = await tryRequest('desktop:shutdown', { id: 'd' });
      expect(outcome.ok).toBe(false);
      if (!outcome.ok) expect(outcome.error.code).toBe('disconnected');
      expect(refusals.every((r) => !r.tellUser)).toBe(true);
    });
  });
});

// The page's link to Photino's native bridge. MessageBridge is constructed once at import, so each
// case builds a fresh one (the class is not exported) against a stubbed window.
describe('MessageBridge on Photino', () => {
  const Bridge = (messageBridge as any).constructor as new () => any;
  const ORIGIN_HALF = 'ab12';
  const TOP_HALF = 'cd34';
  const KEY = ORIGIN_HALF + TOP_HALF;
  const KEY_REPLY = `{"type":"window:key","payload":{"half":"${TOP_HALF}","originHalf":true}}`;
  const served = () => Promise.resolve({ text: () => Promise.resolve(`{"half":"${ORIGIN_HALF}"}`) });
  const settle = () => vi.advanceTimersByTimeAsync(0);
  let savedWindow: unknown;
  let route: Mock;

  /** A WebKit window: what the page posted, and the native side's way to speak to it. */
  function webkit(more: object = {}) {
    const posted: string[] = [];
    const callbacks: Array<(m: string) => void> = [];
    (globalThis as any).window = {
      external: { sendMessage: (m: string) => posted.push(m), receiveMessage: (cb: (m: string) => void) => callbacks.push(cb) },
      location: { reload: vi.fn() },
      ...more
    };
    const bridge = new Bridge();
    const hellos = () => posted.filter((m) => m.startsWith('{"type":"window:hello"')); // WindowPageKey.HelloPrefix
    return { bridge, posted, hellos, helloId: () => JSON.parse(hellos()[0]).payload.correlationId as string, hear: (m: string) => callbacks.forEach((cb) => cb(m)) };
  }

  beforeEach(() => {
    savedWindow = (globalThis as any).window;
    vi.useFakeTimers();
    route = vi.fn(served);
    vi.stubGlobal('fetch', route);
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    (globalThis as any).window = savedWindow;
  });

  it('WebKit (Linux, macOS): registers through external.receiveMessage, and replies reach handlers', async () => {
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
    await settle();
    callbacks.forEach((cb) => cb(KEY_REPLY));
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

  it('asks for the key, holds everything until it has both halves, then sends it all with the key, in order', async () => {
    const { bridge, posted, hellos, hear } = webkit();
    expect(hellos()).toHaveLength(1);
    expect(route).toHaveBeenCalledWith('/window-key', expect.anything()); // WindowPageKey.Route
    expect(bridge.getConnectionStatus()).toBe('connecting');
    expect(bridge.send('a:one', { n: 1 })).toBe('queued');
    await settle();
    expect(posted).toHaveLength(1);

    hear(KEY_REPLY);
    expect(bridge.getConnectionStatus()).toBe('connected');
    expect(bridge.send('a:two', { n: 2 })).toBe('sent');
    const after = posted.slice(1);
    expect(after.every((m) => m.startsWith(`${KEY} {`))).toBe(true);
    expect(after.map((m) => JSON.parse(m.slice(KEY.length + 1)).type)).toEqual(['a:one', 'config:trace:subscribe', 'a:two']);
  });

  it('opens in either order, and not on one half alone', async () => {
    let answer!: (r: unknown) => void;
    route.mockReturnValueOnce(new Promise((r) => (answer = r)));
    const { bridge, posted, hear } = webkit();
    hear(KEY_REPLY);
    expect(bridge.getConnectionStatus()).toBe('connecting');
    expect(posted).toHaveLength(1);
    answer(await served());
    await settle();
    expect(bridge.getConnectionStatus()).toBe('connected');
    expect(posted[1].startsWith(`${KEY} {`)).toBe(true);
  });

  it('asks again until it is answered: a lost hello, a lost answer and a failed read all heal', async () => {
    route.mockRejectedValueOnce(new Error('not yet')).mockResolvedValueOnce({ text: () => Promise.resolve('<!doctype html>') });
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    let failing = true;
    const { bridge, hellos, hear } = webkit();
    const { sendMessage } = (globalThis as any).window.external;
    (globalThis as any).window.external.sendMessage = (m: string) => {
      if (failing) throw new Error('no window');
      sendMessage(m);
    };
    await vi.advanceTimersByTimeAsync(1000);
    expect(hellos()).toHaveLength(1);
    failing = false;
    await vi.advanceTimersByTimeAsync(2000);
    expect(hellos()).toHaveLength(2);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(hellos().length).toBeGreaterThan(10);
    hear(KEY_REPLY);
    expect(bridge.getConnectionStatus()).toBe('connected');
    const asked = hellos().length;
    await vi.advanceTimersByTimeAsync(60_000);
    expect(hellos()).toHaveLength(asked);
    warn.mockRestore();
  });

  it.each([
    ['origin', 'reads from its own origin', 'answer to the hello'],
    ['top', 'answer to the hello', 'reads from its own origin'],
    ['both', 'reads from its own origin and the window', 'ab12']
  ])('says once which half never came (%s), without its value', async (missing, named, unnamed) => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    // The bridge's own: the worker is shared, and a timer the file before left pending may warn in here.
    const warned = () => warn.mock.calls.map(String).filter((said) => said.startsWith('[MessageBridge]'));
    if (missing !== 'top') route.mockRejectedValue(new Error('no'));
    const { bridge, hear } = webkit();
    if (missing === 'origin') hear(KEY_REPLY);
    await vi.advanceTimersByTimeAsync(3_000);
    expect(warned()).toEqual([]);
    await vi.advanceTimersByTimeAsync(120_000);
    expect(bridge.getConnectionStatus()).not.toBe('connected');
    expect(warned()).toHaveLength(1);
    const [said] = warned();
    expect(said).toContain(named);
    expect(said).not.toContain(unnamed);
    for (const half of [ORIGIN_HALF, TOP_HALF]) expect(said).not.toContain(half);
    warn.mockRestore();
  });

  it('a page in a frame does not say hello, whatever its engine offers it', () => {
    class Socket {}
    vi.stubGlobal('WebSocket', Socket);
    const { posted } = webkit({ top: {} });
    expect(posted).toHaveLength(0);
    expect(route).not.toHaveBeenCalled();
  });

  it('never hands the key to a handler, and a second answer changes nothing', async () => {
    const { bridge, posted, hear } = webkit();
    const handler = vi.fn();
    bridge.on('window:key', handler);
    await settle();
    hear(KEY_REPLY);
    const sent = posted.length;
    hear(KEY_REPLY);
    expect(handler).not.toHaveBeenCalled();
    expect(posted).toHaveLength(sent);
  });

  it('a page from a dev server needs the top half alone', () => {
    const { bridge, posted, hear } = webkit();
    hear(`{"type":"window:key","payload":{"half":"${TOP_HALF}","originHalf":false}}`);
    expect(bridge.getConnectionStatus()).toBe('connected');
    expect(posted[1].startsWith(`${TOP_HALF} {`)).toBe(true);
  });

  it('a backend older than the key: its unknown-type error for this hello opens the channel without one', async () => {
    route.mockResolvedValue({ text: () => Promise.resolve('Not found') });
    const { bridge, posted, helloId, hear } = webkit();
    const errors = vi.fn();
    bridge.on('error', errors);
    bridge.send('a:one', {});
    await vi.advanceTimersByTimeAsync(1000); // a second hello went out before the first was answered
    const refusal = JSON.stringify({ type: 'error', payload: { code: 'unknown_type', correlationId: helloId() } });
    hear(refusal);
    expect(bridge.getConnectionStatus()).toBe('connected');
    expect(posted.at(-2)).toBe('{"type":"a:one","payload":{}}');
    hear(refusal);
    expect(errors).not.toHaveBeenCalled();
  });

  it('a reply meant for the page before a reload does not open the channel, and still reaches its handler', async () => {
    const { bridge, posted, hear } = webkit();
    const handler = vi.fn();
    bridge.on('config:trace', handler);
    await settle();
    hear(JSON.stringify({ type: 'config:trace', payload: { categories: [] } }));
    expect(handler).toHaveBeenCalledOnce();
    expect(bridge.getConnectionStatus()).toBe('connecting');
    expect(posted).toHaveLength(1);
  });
});
