import type { Message } from '$lib/types';
import type { DatabaseRequestMap, DatabaseResponseMap } from '$lib/types/database';
import { refusalOf, refusalReply, safeToDeliverLate, type SendOutcome, type SendRefusal } from '$lib/stores/late-delivery';
import { installPerfGlobal, perfEnabled, perfMark, setPerfEnabled } from '$lib/perf/perf';

type MessageHandler = (payload: unknown) => void;

/**
 * Frontend mirror of BeagleTrace categories. Populated from the backend
 * `config:trace` message (sent in response to our `config:trace:subscribe`
 * handshake on connect) and optionally OR'd with a `localStorage.BEAGLE_TRACE`
 * dev override. Backend env var remains authoritative — the localStorage value
 * can only ADD categories, never remove ones the backend is already emitting
 * on (they are independent diagnostic surfaces).
 *
 * When the set is empty, `traceBus()` is a single `.size === 0` check and
 * returns without allocation — matches the backend's zero-cost-when-off contract.
 */
const enabledTraceCategories = new Set<string>();

const KNOWN_TRACE_CATEGORIES = new Set([
  'routing',
  'pty',
  'bridge',
  'auth',
  'transport',
  'perf',
]);

function loadLocalStorageTraceOverride(): string[] {
  if (typeof window === 'undefined') return [];
  try {
    const raw = window.localStorage?.getItem('BEAGLE_TRACE');
    if (!raw) return [];
    return raw
      .split(',')
      .map((t) => t.trim().toLowerCase())
      .filter((t) => KNOWN_TRACE_CATEGORIES.has(t));
  } catch {
    // localStorage may throw (private mode, disabled storage) — silently ignore.
    return [];
  }
}

function updateTraceCategories(backendCategories: string[]): void {
  enabledTraceCategories.clear();
  for (const cat of backendCategories) {
    if (typeof cat === 'string') enabledTraceCategories.add(cat.toLowerCase());
  }
  for (const cat of loadLocalStorageTraceOverride()) {
    enabledTraceCategories.add(cat);
  }
  // Perf recording follows the same gate as the other categories, so a harness only has
  // to set BEAGLE_TRACE=perf on the backend to arm both halves of the measurement.
  setPerfEnabled(enabledTraceCategories.has('perf'));
}

/**
 * Tag a message-bus operation as belonging to a trace category. When that
 * category is enabled, emits `console.debug('[beagle-trace]', {op, ...detail})`.
 * Zero allocation when no categories are enabled: the Set check short-circuits
 * before `detail` is ever evaluated (caller passes a literal object inline).
 */
function traceBus(category: string, op: string, detail: Record<string, unknown>): void {
  if (enabledTraceCategories.size === 0) return;
  if (!enabledTraceCategories.has(category)) return;
  // eslint-disable-next-line no-console
  console.debug('[beagle-trace]', { op, category, ...detail });
}

// Derive WebSocket URL from current page location to work through any proxy
function getWebSocketUrl(): string {
  if (typeof window === 'undefined') return 'ws://localhost:5280';

  const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
  const host = window.location.host;
  return `${protocol}//${host}/ws`;
}

/**
 * Asked before every WebSocket (re)connect (web host only, docs/design/web-client/W3-contract.md §3):
 * `connect` opens the socket, `wait` tries again after the usual delay, `stop` leaves the link down until
 * {@link MessageBridge.retryConnect} is called (the device is no longer paired). The mobile shell sets it to
 * `ensureDeviceSession`, so a socket is opened only with a session cookie in place.
 */
export type ConnectGate = () => Promise<'connect' | 'wait' | 'stop'>;

/** Status of the GUI↔backend transport link (dev WebSocket or Photino native bridge). */
export type BridgeConnectionStatus = 'connecting' | 'connected' | 'disconnected';

export interface BridgeConnectionChange {
  status: BridgeConnectionStatus;
  /** True when this 'connected' follows an earlier drop (a genuine reconnect, not first connect). */
  reconnected: boolean;
}

type ConnectionListener = (change: BridgeConnectionChange) => void;

/**
 * A message queued during a reconnect gap. The correlation id is kept beside the frame so a
 * request the RPC layer has since given up on can be pulled back out before the flush.
 */
interface QueuedMessage {
  json: string;
  correlationId: string | null;
}

/** Reads the request id off an outbound payload, under either spelling. Blank means none. */
function outboundCorrelationId(payload: unknown): string | null {
  if (!payload || typeof payload !== 'object') return null;
  const record = payload as Record<string, unknown>;
  for (const field of ['correlationId', 'requestId'] as const) {
    const value = record[field];
    if (typeof value === 'string' && value.trim() !== '') return value;
  }
  return null;
}

class MessageBridge {
  private handlers = new Map<string, Set<MessageHandler>>();
  private initialized = false;
  private ws: WebSocket | null = null;
  private pendingMessages: QueuedMessage[] = [];

  // Transport-link status, distinct from any per-host remote connection state. Lets stores learn
  // the backend link dropped/reconnected (show a disconnected indicator, fail-fast pending RPCs).
  private connectionStatus: BridgeConnectionStatus = 'connecting';
  private hasConnectedBefore = false;
  private connectionListeners = new Set<ConnectionListener>();
  private connectGate: ConnectGate | null = null;
  private gateRun = 0;

  private refusalListeners = new Set<(refusal: SendRefusal) => void>();

  // Cap the reconnect-gap queue so a long backend outage can't grow it without bound. A message
  // past it is refused to its caller; what is already held was promised delivery and stays.
  static readonly MAX_PENDING = 1000;

  constructor() {
    this.initialize();
  }

  /** Current transport-link status. */
  getConnectionStatus(): BridgeConnectionStatus {
    return this.connectionStatus;
  }

  /**
   * Subscribe to transport-link status changes (connecting/connected/disconnected).
   * Returns an unsubscribe function.
   */
  onConnectionChange(handler: ConnectionListener): () => void {
    this.connectionListeners.add(handler);
    return () => {
      this.connectionListeners.delete(handler);
    };
  }

  private setConnectionStatus(status: BridgeConnectionStatus, reconnected = false): void {
    if (this.connectionStatus === status) return;
    this.connectionStatus = status;
    const change: BridgeConnectionChange = { status, reconnected };
    this.connectionListeners.forEach((listener) => {
      try {
        listener(change);
      } catch (err) {
        console.error('[MessageBridge] connection listener error:', err);
      }
    });
  }

  /**
   * A message that can't be sent right now: held for the reconnect, or refused — because it must
   * not arrive late (late-delivery.ts) or because the hold is full. Before the first connect
   * everything is held: that is a page starting up, seconds old, with nothing on screen to act on.
   */
  private sendLater(json: string, type: string, payload: unknown): SendOutcome {
    const refused = this.hasConnectedBefore && !safeToDeliverLate(type) ? 'refused'
      : this.pendingMessages.length >= MessageBridge.MAX_PENDING ? 'full' : null;
    if (!refused) {
      this.pendingMessages.push({ json, correlationId: outboundCorrelationId(payload) });
      return 'queued';
    }
    console.warn(`[MessageBridge] not sent, link down (${refused}):`, type);
    // After the caller's own tick: a sender files the id it sent with once `send` has returned.
    queueMicrotask(() => {
      const reply = refusalReply(type, payload);
      if (reply) this.handleIncomingMessage(reply);
      const refusal = refusalOf(type, refused, payload);
      this.refusalListeners.forEach((listener) => listener(refusal));
    });
    return refused;
  }

  /** Told of every message that was refused while the link was down. Returns an unsubscribe. */
  onSendRefused(listener: (refusal: SendRefusal) => void): () => void {
    this.refusalListeners.add(listener);
    return () => { this.refusalListeners.delete(listener); };
  }

  /**
   * Drop a queued request that nobody is waiting for any more.
   *
   * The reconnect-gap queue and the RPC layer disagree about a request sent during the gap: the
   * queue holds the frame to replay on reconnect, while `rpc.ts` fails the request as
   * `disconnected` (or times it out) the moment the link drops. Replaying it anyway runs a
   * request whose caller has already been told it failed — a second `sm:connect`, a duplicate
   * write — with a reply that matches nothing. The RPC layer calls this as it settles, so a
   * settled request never reaches the wire.
   */
  discardQueued(correlationId: string): void {
    if (this.pendingMessages.length === 0) return;
    this.pendingMessages = this.pendingMessages.filter((m) => m.correlationId !== correlationId);
  }

  /** Number of messages waiting on the reconnect gap. Test/diagnostic use. */
  queuedCount(): number {
    return this.pendingMessages.length;
  }

  private initialize() {
    if (this.initialized) return;
    this.initialized = true;

    if (typeof window === 'undefined') return;

    // Check if running inside Photino
    const isPhotino = 'external' in window && typeof (window as any).external?.sendMessage === 'function';

    if (isPhotino) {
      const deliver = (message: string) => this.handleIncomingMessage(message);
      if ((window as any).chrome?.webview) {
        // WebView2 (Windows): listen on chrome.webview directly. Photino's receiveMessage there adds
        // this same listener, so calling it as well would deliver every message twice.
        (window as any).chrome.webview.addEventListener('message', (event: any) => deliver(event.data));
      } else {
        // WebKit (Linux, macOS): Photino's `window.external.receiveMessage(callback)` REGISTERS a
        // callback, which its native side calls for every message it sends. This used to ASSIGN a
        // handler over it, which registers nothing, so on Linux and macOS the page sent requests
        // and never heard a reply: no session, no output, a window that never got past restore.
        (window as any).external.receiveMessage(deliver);
      }
      // Photino is immediately "connected" — handshake now. The native bridge has no
      // reconnect lifecycle, so this is a one-shot transition to connected.
      this.subscribeTraceConfig();
      this.hasConnectedBefore = true;
      this.setConnectionStatus('connected');
      // The backend's outbound queue overflowed (a stalled page) and dropped messages this page
      // cannot detect — replies, completions, terminal output. Over WebSocket that overflow drops
      // the connection and the reconnect restores; this bridge cannot reconnect, so reload and let
      // restore rebuild the page from the backend, which kept everything (PhotinoTransport).
      this.on('transport:overflowed', () => {
        console.warn('[MessageBridge] backend dropped messages to this page; reloading to resync');
        window.location.reload();
      });
    } else {
      // Browser dev mode - connect via WebSocket
      this.connectWebSocket();
    }

    // Wire the backend config:trace reply into the local category set. Registered
    // once at bridge init so reconnects (which re-subscribe) refresh the set.
    this.on<{ categories?: string[] }>('config:trace', (payload) => {
      const cats = Array.isArray(payload?.categories) ? payload!.categories! : [];
      updateTraceCategories(cats);
      traceBus('transport', 'config_trace_received', { categories: Array.from(enabledTraceCategories) });
    });
  }

  /**
   * Handshake: ask backend which BEAGLE_TRACE categories are enabled.
   * Called on every (re)connect so frontend state mirrors the backend process.
   */
  private subscribeTraceConfig(): void {
    this.send('config:trace:subscribe', {});
  }

  /**
   * Installs the connect gate. A socket that is not yet open is dropped and the connect re-run through the
   * gate, so a page that sets it right after import never keeps an ungated first attempt.
   */
  setConnectGate(gate: ConnectGate | null): void {
    this.connectGate = gate;
    if (typeof WebSocket === 'undefined' || (window as any).external?.sendMessage) return;
    if (this.ws && this.ws.readyState === WebSocket.OPEN) return;
    void this.gatedConnect();
  }

  /** Runs the connect again after the gate said `stop` (e.g. once the device has paired). */
  retryConnect(): void {
    if (this.ws && this.ws.readyState === WebSocket.OPEN) return;
    void this.gatedConnect();
  }

  private async gatedConnect(): Promise<void> {
    const run = ++this.gateRun;
    if (this.connectGate) {
      let verdict: 'connect' | 'wait' | 'stop';
      try {
        verdict = await this.connectGate();
      } catch {
        verdict = 'wait';
      }
      if (run !== this.gateRun) return; // a newer attempt owns the link
      if (verdict === 'stop') {
        this.dropSocket();
        this.setConnectionStatus('disconnected');
        return;
      }
      if (verdict === 'wait') {
        this.setConnectionStatus('disconnected');
        setTimeout(() => {
          if (run === this.gateRun) void this.gatedConnect();
        }, 2000);
        return;
      }
    }
    this.connectWebSocket();
  }

  private dropSocket(): void {
    if (!this.ws) return;
    this.ws.onopen = null;
    this.ws.onmessage = null;
    this.ws.onclose = null;
    this.ws.onerror = null;
    if (this.ws.readyState === WebSocket.OPEN || this.ws.readyState === WebSocket.CONNECTING) this.ws.close();
    this.ws = null;
  }

  private connectWebSocket() {
    // Clean up any existing socket to prevent stale event handlers from firing
    // after we've created a new connection.
    if (this.ws) {
      this.ws.onopen = null;
      this.ws.onmessage = null;
      this.ws.onclose = null;
      this.ws.onerror = null;
      // Only close if not already closing/closed
      if (this.ws.readyState === WebSocket.OPEN || this.ws.readyState === WebSocket.CONNECTING) {
        this.ws.close();
      }
      this.ws = null;
    }

    const wsUrl = getWebSocketUrl();
    console.log('[MessageBridge] Connecting to dev server:', wsUrl);

    this.setConnectionStatus('connecting');

    const ws = new WebSocket(wsUrl);
    this.ws = ws;

    ws.onopen = () => {
      if (this.ws !== ws) return; // Stale socket
      console.log('[MessageBridge] Connected to dev server');

      // Send what was held for this connect. A socket that closes during the flush leaves the rest
      // held for the next one.
      const toSend = this.pendingMessages;
      this.pendingMessages = [];
      for (const msg of toSend) {
        if (ws.readyState === WebSocket.OPEN) {
          ws.send(msg.json);
        } else {
          this.pendingMessages.push(msg);
        }
      }

      // Backend is the authoritative source for BEAGLE_TRACE — handshake every connect.
      this.subscribeTraceConfig();

      // Announce the link is up. `reconnected` is true only when we'd connected before, so
      // subscribers can distinguish first-connect from recovery (e.g. to trigger a resync).
      const reconnected = this.hasConnectedBefore;
      this.hasConnectedBefore = true;
      this.setConnectionStatus('connected', reconnected);
    };

    ws.onmessage = (event) => {
      if (this.ws !== ws) return; // Stale socket
      this.handleIncomingMessage(event.data);
    };

    ws.onclose = () => {
      if (this.ws !== ws) return; // Stale socket
      console.log('[MessageBridge] Disconnected from dev server');
      this.ws = null;

      // Notify subscribers the link dropped BEFORE the reconnect timer, so stores can fail-fast
      // pending RPCs and surface a disconnected indicator instead of hanging.
      this.setConnectionStatus('disconnected');

      // Reconnect after a delay (through the gate, when one is set: a session that ended — 4401 — or a
      // device that was revoked — 4403 — is re-checked before another socket is opened).
      setTimeout(() => (this.connectGate ? void this.gatedConnect() : this.connectWebSocket()), 2000);
    };

    ws.onerror = (error) => {
      if (this.ws !== ws) return; // Stale socket — ignore
      // WebSocket errors are intentionally vague (security spec).
      // If the socket is still CONNECTING, this is usually a transient
      // connection failure that onclose + reconnect will handle.
      // Only log as error if we're fully connected (unexpected interruption).
      const isConnected = ws.readyState === WebSocket.OPEN;
      const logFn = isConnected ? console.error : console.warn;
      logFn('[MessageBridge] WebSocket error (will retry):', {
        readyState: ws.readyState,
        url: ws.url,
        isTrusted: (error as any).isTrusted,
      });
    };
  }

  private handleIncomingMessage(data: string | unknown) {
    try {
      const message: Message = typeof data === 'string' ? JSON.parse(data) : data;

      if (!message.type) {
        console.warn('Received message without type:', message);
        return;
      }

      // Routing category covers message-bus dispatch (in + out).
      traceBus('routing', 'bus_receive', { messageType: message.type });

      const handlers = this.handlers.get(message.type);
      if (handlers) {
        // Handler fan-out is synchronous on the socket callback, so a slow subscriber
        // delays every later frame — including PTY echo. Mirrors backend "msg.in".
        const t0 = perfEnabled() ? performance.now() : 0;
        handlers.forEach((handler) => {
          try {
            handler(message.payload);
          } catch (err) {
            console.error(`Error in handler for ${message.type}:`, err);
          }
        });
        if (perfEnabled()) perfMark('fe.msg.in', performance.now() - t0, message.type);
      }
    } catch (err) {
      console.error('Failed to parse message:', err, data);
    }
  }

  /**
   * Subscribe to a message type
   */
  on<T>(type: string, handler: (payload: T) => void): () => void {
    if (!this.handlers.has(type)) {
      this.handlers.set(type, new Set());
    }
    this.handlers.get(type)!.add(handler as MessageHandler);

    // Return unsubscribe function
    return () => {
      this.handlers.get(type)?.delete(handler as MessageHandler);
    };
  }

  /**
   * Send a message to the C# backend. With the link down it is held or refused ({@link sendLater});
   * a caller with something to keep (a typed value, a question) reads the outcome.
   */
  send<T>(type: string, payload: T): SendOutcome {
    // Serialize + transport-handoff cost. On the typing path this runs per keystroke,
    // so it is a direct component of input latency. Mirrors backend "msg.out".
    const t0 = perfEnabled() ? performance.now() : 0;
    const message: Message<T> = { type, payload };
    const json = JSON.stringify(message);

    traceBus('routing', 'bus_send', { messageType: type });

    if (typeof window === 'undefined') return 'sent';

    let outcome: SendOutcome = 'sent';
    // Photino message sending
    if ('external' in window && typeof (window as any).external?.sendMessage === 'function') {
      (window as any).external.sendMessage(json);
    } else if (typeof (window as any).chrome?.webview?.postMessage === 'function') {
      // WebView2 fallback
      (window as any).chrome.webview.postMessage(json);
    } else if (this.ws) {
      // WebSocket dev mode
      // Use readyState directly to avoid races with onclose/onerror handlers.
      // OPEN = 1, CONNECTING = 0, CLOSING = 2, CLOSED = 3
      if (this.ws.readyState === WebSocket.OPEN) {
        this.ws.send(json);
      } else {
        // CONNECTING, CLOSING, or CLOSED. The onopen handler flushes what is held.
        outcome = this.sendLater(json, type, payload);
      }
    } else {
      // Dev mode during the reconnect gap: the socket has been nulled and not yet recreated.
      outcome = this.sendLater(json, type, payload);
    }

    if (perfEnabled()) perfMark('fe.msg.out', performance.now() - t0, type);
    return outcome;
  }
}

// Singleton instance
export const messageBridge = new MessageBridge();

// Expose window.__beaglePerf as soon as the bridge exists, regardless of whether perf is
// currently armed — a harness needs the handle available to call setEnabled/reset before
// it starts driving, not only after the backend handshake lands.
installPerfGlobal();

// Convenience functions
export function send<K extends keyof DatabaseRequestMap>(type: K, payload: DatabaseRequestMap[K]): SendOutcome;
// K defaults to string so the repo-wide single-type-arg pattern `send<Payload>('x', …)` still
// resolves (explicit type args disable inference for the rest — without the default, every legacy
// call would need a second arg). Untyped db:* calls still route to the sealed map overload above.
export function send<T, K extends string = string>(type: K extends `db:${string}` ? never : K, payload: T): SendOutcome;
export function send<T>(type: string, payload: T): SendOutcome {
  return messageBridge.send(type, payload);
}

export function on<K extends keyof DatabaseResponseMap>(type: K, handler: (payload: DatabaseResponseMap[K]) => void): () => void;
// See send(): the K default keeps the legacy `on<Payload>('x', …)` single-type-arg calls working.
export function on<T, K extends string = string>(type: K extends `db:${string}` ? never : K, handler: (payload: T) => void): () => void;
export function on<T>(type: string, handler: (payload: T) => void): () => void {
  return messageBridge.on(type, handler);
}

/**
 * Drop a reconnect-gap-queued request the RPC layer has already settled, so it is not replayed
 * against a backend whose reply nobody is waiting for. See `MessageBridge.discardQueued`.
 */
export function discardQueued(correlationId: string): void {
  messageBridge.discardQueued(correlationId);
}

/** Told of every message refused while the link was down (late-delivery.ts). Returns an unsubscribe function. */
export function onSendRefused(listener: (refusal: SendRefusal) => void): () => void {
  return messageBridge.onSendRefused(listener);
}

/** Subscribe to GUI↔backend transport-link status changes. Returns an unsubscribe function. */
export function onConnectionChange(handler: (change: BridgeConnectionChange) => void): () => void {
  return messageBridge.onConnectionChange(handler);
}

/** Current GUI↔backend transport-link status. */
export function getConnectionStatus(): BridgeConnectionStatus {
  return messageBridge.getConnectionStatus();
}
